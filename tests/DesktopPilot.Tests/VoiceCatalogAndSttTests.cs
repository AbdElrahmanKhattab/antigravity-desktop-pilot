using System.Net;
using System.Security.Cryptography;
using System.Text;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Voice;
using Whisper.net.LibraryLoader;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class VoiceCatalogAndSttTests
{
    [Fact]
    public void SttCatalog_Has_LargeV3Turbo_As_Recommended_Default_And_Valid_Sha256_Hashes()
    {
        Assert.Equal("large-v3-turbo-q5_0", VoiceModelCatalog.DefaultSttModelId);
        var turbo = VoiceModelCatalog.FindSttTier(VoiceModelCatalog.DefaultSttModelId);
        Assert.NotNull(turbo);
        Assert.True(turbo!.IsRecommended);
        Assert.Equal("ggml-large-v3-turbo-q5_0.bin", turbo.FileName);

        // Aliases map cleanly
        Assert.Equal("large-v3-turbo-q5_0", VoiceModelCatalog.FindSttTier("turbo")!.Id);
        Assert.Equal("large-v3-q5_0", VoiceModelCatalog.FindSttTier("large")!.Id);
        Assert.Equal("medium-q5_0", VoiceModelCatalog.FindSttTier("medium")!.Id);
        Assert.Equal("small-q5_1", VoiceModelCatalog.FindSttTier("lite")!.Id);
        Assert.True(VoiceModelCatalog.FindSttTier("none")!.IsNoneOption);

        foreach (var tier in VoiceModelCatalog.SttTiers.Where(t => !t.IsNoneOption))
        {
            Assert.Equal(64, tier.ExpectedSha256.Length);
            Assert.True(tier.ExpectedSha256.All(Uri.IsHexDigit), $"Invalid SHA-256 for {tier.Id}");
            Assert.StartsWith("https://", tier.DownloadUrl, StringComparison.OrdinalIgnoreCase);
            Assert.True(tier.SizeBytes > 100_000_000);
        }
    }

    [Fact]
    public void TtsCatalog_Enforces_Kokoro_EnglishOnly_And_Has_Valid_Piper_Checksums()
    {
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("edge", "ar"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("edge", "en"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("piper", "ar"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("piper", "en"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("windows", "ar"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("windows", "en"));

        // Kokoro-82M is strictly English Only
        Assert.False(VoiceModelCatalog.IsProviderSelectableForLanguage("kokoro", "ar"));
        Assert.True(VoiceModelCatalog.IsProviderSelectableForLanguage("kokoro", "en"));
        Assert.Equal("English Only", VoiceModelCatalog.FindTtsProvider("kokoro")!.ArabicDisabledTag);
        Assert.Empty(VoiceModelCatalog.GetVoicesForLanguage("kokoro", "ar"));
        Assert.NotEmpty(VoiceModelCatalog.GetVoicesForLanguage("kokoro", "en"));

        var piperVoices = VoiceModelCatalog.TtsVoices.Where(v => v.ProviderId == "piper").ToList();
        Assert.Contains(piperVoices, v => v.VoiceId == "ar_JO-kareem-medium" && v.LanguageCode == "ar");
        foreach (var v in piperVoices)
        {
            Assert.Equal(2, v.Artifacts.Count);
            foreach (var art in v.Artifacts)
            {
                Assert.Equal(64, art.ExpectedSha256.Length);
                Assert.True(art.ExpectedSha256.All(Uri.IsHexDigit));
            }
        }
    }

    [Fact]
    public void ResolveBestAvailableSttModel_Prefers_AppData_Models_Dir_And_Falls_Back_To_Legacy_And_Other_Tiers()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-stt-res-{Guid.NewGuid():N}");
        try
        {
            var modelsRoot = Path.Combine(tempRoot, "models");
            var legacyBase = Path.Combine(tempRoot, "app");
            var legacyDir = Path.Combine(legacyBase, "vendor", "whisper-models");
            var sttDir = Path.Combine(modelsRoot, "stt");
            Directory.CreateDirectory(legacyDir);
            Directory.CreateDirectory(sttDir);

            // 1. Only legacy small-q5_1 exists -> requesting turbo gracefully falls back to installed small-q5_1
            var legacySmall = Path.Combine(legacyDir, "ggml-small-q5_1.bin");
            File.WriteAllText(legacySmall, "legacy-small");
            var (p1, t1) = VoiceModelCatalog.ResolveBestAvailableSttModel("large-v3-turbo-q5_0", modelsRoot, legacyBase);
            Assert.Equal(legacySmall, p1);
            Assert.Equal("small-q5_1", t1!.Id);

            // 2. User sets "none" -> strictly returns null even if models exist
            var (pNone, tNone) = VoiceModelCatalog.ResolveBestAvailableSttModel("none", modelsRoot, legacyBase);
            Assert.Null(pNone);
            Assert.True(tNone!.IsNoneOption);

            // 3. Install preferred turbo in %LOCALAPPDATA%\models\stt -> wins over legacy
            var appDataTurbo = Path.Combine(sttDir, "ggml-large-v3-turbo-q5_0.bin");
            File.WriteAllText(appDataTurbo, "appdata-turbo");
            var (p2, t2) = VoiceModelCatalog.ResolveBestAvailableSttModel("large-v3-turbo-q5_0", modelsRoot, legacyBase);
            Assert.Equal(appDataTurbo, p2);
            Assert.Equal("large-v3-turbo-q5_0", t2!.Id);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ModelDownloadService_Streams_Verifies_Sha256_Skips_Verified_And_Deletes_Corrupt_Temp()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-dl-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            byte[] payload = Encoding.UTF8.GetBytes(new string('A', 128_000));
            string validSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            int requestCount = 0;

            var handler = new StubHttpHandler(_ =>
            {
                requestCount++;
                // Fail first attempt with transient HttpRequestException to test Retry
                if (requestCount == 1)
                    throw new HttpRequestException("Simulated transient blip");
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
                resp.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(resp);
            });

            using var http = new HttpClient(handler);
            using var dl = new ModelDownloadService(http);

            var destPath = Path.Combine(tempRoot, "stt", "test-model.bin");
            var artifact = new ModelArtifactSpec("test", "test-model.bin", "https://example.test/model.bin", validSha, payload.Length, "stt");
            var reports = new List<ModelDownloadProgress>();
            var syncProgress = new SyncProgress<ModelDownloadProgress>(p => reports.Add(p));

            // 1. Download succeeds after 1 transient retry and verifies SHA-256
            var res = await dl.DownloadAndVerifyAsync(artifact, destPath, syncProgress, maxRetries: 2);
            Assert.True(res.Succeeded);
            Assert.False(res.SkippedAlreadyVerified);
            Assert.True(File.Exists(destPath));
            Assert.Equal(2, requestCount);
            Assert.Contains(reports, r => r.Percent >= 99);
            Assert.Empty(Directory.GetFiles(Path.Combine(tempRoot, "stt"), "*.download"));

            // 2. Re-downloading same verified file skips network completely
            var res2 = await dl.DownloadAndVerifyAsync(artifact, destPath, syncProgress);
            Assert.True(res2.Succeeded);
            Assert.True(res2.SkippedAlreadyVerified);
            Assert.Equal(2, requestCount);

            // 3. Disk usage & DeleteModelFile free space accurately
            Assert.Equal(payload.Length, ModelDownloadService.GetInstalledModelsDiskUsageBytes(tempRoot));
            long freed = ModelDownloadService.DeleteModelFile(destPath);
            Assert.Equal(payload.Length, freed);
            Assert.False(File.Exists(destPath));
            Assert.Equal(0, ModelDownloadService.GetInstalledModelsDiskUsageBytes(tempRoot));

            // 4. SHA-256 mismatch throws InvalidDataException and cleans up .download temp file
            var badArtifact = artifact with { ExpectedSha256 = new string('0', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() => dl.DownloadAndVerifyAsync(badArtifact, destPath, maxRetries: 0));
            Assert.False(File.Exists(destPath));
            Assert.Empty(Directory.GetFiles(Path.Combine(tempRoot, "stt"), "*.download"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ModelDownloadService_Cancellation_Cleans_Up_Temp_Download_File()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-dlcancel-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            using var cts = new CancellationTokenSource();
            var handler = new StubHttpHandler(_ =>
            {
                cts.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cts.Token);
            });

            using var http = new HttpClient(handler);
            using var dl = new ModelDownloadService(http);
            var destPath = Path.Combine(tempRoot, "cancelled.bin");
            var artifact = new ModelArtifactSpec("c", "cancelled.bin", "https://example.test/c.bin", new string('a', 64), 1024);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dl.DownloadAndVerifyAsync(artifact, destPath, ct: cts.Token));
            Assert.False(File.Exists(destPath));
            Assert.Empty(Directory.GetFiles(tempRoot, "*.download"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void WhisperProvider_Supports_All_4_Language_Modes_Dynamic_Apps_And_Sensitive_Suppression()
    {
        var knownApps = new[] { "blender", "fl64", "mspaint", "brave" };

        // 1. mixed: auto language + Egyptian/English prompt + dynamic apps
        var (mixedLang, mixedPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("mixed", knownAppNames: knownApps, isSensitiveSessionActive: false);
        Assert.Equal("auto", mixedLang);
        Assert.NotNull(mixedPrompt);
        Assert.Contains("blender", mixedPrompt);
        Assert.Contains("mspaint", mixedPrompt);
        Assert.Contains("بايلوت", mixedPrompt);

        // 2. mixed during Sensitive Session MUST NOT leak app memory names into prompt
        var (_, sensPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("mixed", knownAppNames: knownApps, isSensitiveSessionActive: true);
        Assert.NotNull(sensPrompt);
        Assert.DoesNotContain("Apps:", sensPrompt);

        // 3. auto: auto language + null prompt
        var (autoLang, autoPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("auto", knownAppNames: knownApps);
        Assert.Equal("auto", autoLang);
        Assert.Null(autoPrompt);

        // 4. ar: forced Arabic
        var (arLang, arPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("ar");
        Assert.Equal("ar", arLang);
        Assert.Contains("باللغة العربية", arPrompt!);

        // 5. en: forced English
        var (enLang, enPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("en");
        Assert.Equal("en", enLang);
        Assert.Contains("English", enPrompt!);
    }

    [Fact]
    public void WhisperProvider_NoSpeechProbability_Filter_And_Backend_Label_Work()
    {
        Assert.True(WhisperNetVoiceProvider.ShouldKeepSegment("افتح Brave", 0.12f));
        Assert.True(WhisperNetVoiceProvider.ShouldKeepSegment("Open Chess", 0.64f));
        Assert.False(WhisperNetVoiceProvider.ShouldKeepSegment("noise hallucination", 0.65f));
        Assert.False(WhisperNetVoiceProvider.ShouldKeepSegment("   ", 0.05f));

        Assert.Equal("Vulkan GPU", WhisperNetVoiceProvider.FormatBackendName(RuntimeLibrary.Vulkan));
        Assert.Equal("CUDA GPU", WhisperNetVoiceProvider.FormatBackendName(RuntimeLibrary.Cuda));
        Assert.Equal("CPU", WhisperNetVoiceProvider.FormatBackendName(RuntimeLibrary.Cpu));
        Assert.Equal("CPU (No AVX)", WhisperNetVoiceProvider.FormatBackendName(RuntimeLibrary.CpuNoAvx));
    }

    [Fact]
    public void UserPreferences_Persists_All_Voice_Settings_And_Clamps_Invalid_Values()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"dp-vprefs-{Guid.NewGuid():N}", "settings.json");
        try
        {
            var store = new UserPreferencesStore(tempFile);
            var saved = new UserPreferences
            {
                SelectedSttModelId = "large-v3-turbo-q5_0",
                SttLanguageMode = "AR",
                TtsActivationMode = "always",
                ArabicTtsProviderId = "piper",
                ArabicVoiceId = "ar_JO-kareem-medium",
                EnglishTtsProviderId = "kokoro",
                EnglishVoiceId = "af_heart",
                TtsSpeechRate = 2.5, // out of range -> clamped to 1.3
                TtsReplyLanguage = "en",
                TtsStyle = "narrate",
                AllowVoiceBargeInWhileSpeaking = true,
                WakeWords = "بايلوت,jarvis"
            };
            store.Save(saved);

            var loaded = store.Load();
            Assert.Equal("large-v3-turbo-q5_0", loaded.SelectedSttModelId);
            Assert.Equal("ar", loaded.SttLanguageMode);
            Assert.Equal("always", loaded.TtsActivationMode);
            Assert.Equal("piper", loaded.ArabicTtsProviderId);
            Assert.Equal("ar_JO-kareem-medium", loaded.ArabicVoiceId);
            Assert.Equal("kokoro", loaded.EnglishTtsProviderId);
            Assert.Equal("af_heart", loaded.EnglishVoiceId);
            Assert.Equal(1.3, loaded.TtsSpeechRate);
            Assert.Equal("en", loaded.TtsReplyLanguage);
            Assert.Equal("narrate", loaded.TtsStyle);
            Assert.True(loaded.AllowVoiceBargeInWhileSpeaking);
            Assert.Equal("بايلوت,jarvis", loaded.WakeWords);
        }
        finally
        {
            var dir = Path.GetDirectoryName(tempFile)!;
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
