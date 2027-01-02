using System.IO;

namespace DesktopPilot.Core.Voice;

public sealed record ModelArtifactSpec(
    string Id,
    string FileName,
    string DownloadUrl,
    string ExpectedSha256,
    long SizeBytes,
    string RelativeSubDir = "");

public sealed record SttModelTier(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    string ExpectedSha256,
    long SizeBytes,
    string Badge,
    string Description,
    bool IsRecommended = false,
    bool IsNoneOption = false)
{
    public ModelArtifactSpec ToArtifactSpec() =>
        new(Id, FileName, DownloadUrl, ExpectedSha256, SizeBytes, "stt");
}

public sealed record TtsProviderDescriptor(
    string Id,
    string DisplayName,
    bool IsOnline,
    bool SupportsArabic,
    bool SupportsEnglish,
    string SizeHint,
    string ArabicDisabledTag,
    string Description);

public sealed record TtsVoiceDescriptor(
    string ProviderId,
    string VoiceId,
    string DisplayName,
    string LanguageCode,
    string DialectLabel,
    long ApproximateSizeBytes,
    IReadOnlyList<ModelArtifactSpec> Artifacts,
    string? UpstreamPreviewUrl = null,
    string? PreviewPackEntryName = null);

public static class VoiceModelCatalog
{
    public const string DefaultSttModelId = "large-v3-turbo-q5_0";
    public const string NoneSttModelId = "none";

    public const string SttModeMixed = "mixed";
    public const string SttModeAuto = "auto";
    public const string SttModeArabic = "ar";
    public const string SttModeEnglish = "en";

    public const string TtsProviderEdge = "edge";
    public const string TtsProviderPiper = "piper";
    public const string TtsProviderKokoro = "kokoro";
    public const string TtsProviderWindows = "windows";

    public const string TtsActivationVoiceOnly = "voice_only";
    public const string TtsActivationAlways = "always";
    public const string TtsActivationMuted = "muted";

    public const string TtsReplyMatch = "match";
    public const string TtsReplyArabic = "ar";
    public const string TtsReplyEnglish = "en";

    public const string TtsStyleConcise = "concise";
    public const string TtsStyleNarrate = "narrate";
    public const string TtsStyleFull = "full";

    public const string DefaultArabicTtsProviderId = TtsProviderEdge;
    public const string DefaultArabicVoiceId = "ar-EG-SalmaNeural";
    public const string DefaultEnglishTtsProviderId = TtsProviderEdge;
    public const string DefaultEnglishVoiceId = "en-US-AndrewMultilingualNeural";

    public static ModelArtifactSpec PiperWindowsRuntimeArtifact { get; } = new(
        Id: "piper-windows-x64-runtime",
        FileName: "piper_windows_amd64.zip",
        DownloadUrl: "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip",
        ExpectedSha256: "f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea",
        SizeBytes: 22_477_236,
        RelativeSubDir: "tts\\piper\\runtime");

    public static ModelArtifactSpec KokoroWindowsRuntimeArtifact { get; } = new(
        Id: "kokoro-sherpa-onnx-win-x64-runtime",
        FileName: "sherpa-onnx-v1.13.8-win-x64-shared-MT-MinSizeRel.tar.bz2",
        DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/v1.13.8/sherpa-onnx-v1.13.8-win-x64-shared-MT-MinSizeRel.tar.bz2",
        ExpectedSha256: "5d39e1510923e88471276adebb5b40e3bd15fe09a20b79bed34f01af4a8e4b20",
        SizeBytes: 21_480_254,
        RelativeSubDir: "tts\\kokoro\\runtime");

    public static ModelArtifactSpec KokoroEnglishModelArtifact { get; } = new(
        Id: "kokoro-int8-en-v0_19",
        FileName: "kokoro-int8-en-v0_19.tar.bz2",
        DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-int8-en-v0_19.tar.bz2",
        ExpectedSha256: "c9f0dd393615805b0bab050c340834d5e684e732aec91c0e860cd30e982c08bd",
        SizeBytes: 103_248_205,
        RelativeSubDir: "tts\\kokoro\\model");

    public static string DefaultModelsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AntigravityDesktopPilot",
        "models");

    public static string GetSttDirectory(string? modelsRoot = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(modelsRoot) ? DefaultModelsRoot : modelsRoot, "stt");

    public static string GetTtsDirectory(string? modelsRoot = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(modelsRoot) ? DefaultModelsRoot : modelsRoot, "tts");

    public static string GetSttModelPath(string modelId, string? modelsRoot = null)
    {
        var tier = FindSttTier(modelId);
        if (tier is null || tier.IsNoneOption || string.IsNullOrWhiteSpace(tier.FileName))
            return string.Empty;
        return Path.Combine(GetSttDirectory(modelsRoot), tier.FileName);
    }

    public static IReadOnlyList<SttModelTier> SttTiers { get; } =
    [
        new(
            Id: "large-v3-turbo-q5_0",
            DisplayName: "Large V3 Turbo (Q5_0)",
            FileName: "ggml-large-v3-turbo-q5_0.bin",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin",
            ExpectedSha256: "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2",
            SizeBytes: 574_041_195,
            Badge: "Recommended",
            Description: "~547 MB · Fast & accurate Egyptian Arabic + English code-switching.",
            IsRecommended: true),
        new(
            Id: "large-v3-q5_0",
            DisplayName: "Large V3 (Q5_0)",
            FileName: "ggml-large-v3-q5_0.bin",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-q5_0.bin",
            ExpectedSha256: "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1",
            SizeBytes: 1_081_140_203,
            Badge: "Max Accuracy",
            Description: "~1.01 GB · Highest Whisper accuracy for noisy rooms & heavy accents."),
        new(
            Id: "medium-q5_0",
            DisplayName: "Medium (Q5_0)",
            FileName: "ggml-medium-q5_0.bin",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium-q5_0.bin",
            ExpectedSha256: "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f",
            SizeBytes: 539_212_467,
            Badge: "Balanced",
            Description: "~514 MB · Solid bilingual accuracy on older CPUs/GPUs."),
        new(
            Id: "small-q5_1",
            DisplayName: "Small (Q5_1)",
            FileName: "ggml-small-q5_1.bin",
            DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin",
            ExpectedSha256: "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb",
            SizeBytes: 190_085_487,
            Badge: "Lite",
            Description: "~181 MB · Lightweight download for low-RAM / fast CPU laptops."),
        new(
            Id: NoneSttModelId,
            DisplayName: "Skip for now",
            FileName: "",
            DownloadUrl: "",
            ExpectedSha256: "",
            SizeBytes: 0,
            Badge: "Text Only",
            Description: "No voice model downloaded. You can install one anytime from Settings.",
            IsNoneOption: true)
    ];

    public static IReadOnlyList<TtsProviderDescriptor> TtsProviders { get; } =
    [
        new(
            Id: TtsProviderEdge,
            DisplayName: "Edge Neural (Online · 0 MB)",
            IsOnline: true,
            SupportsArabic: true,
            SupportsEnglish: true,
            SizeHint: "0 MB",
            ArabicDisabledTag: "",
            Description: "Natural Microsoft Edge Read Aloud voices in RAM. Auto-muted/switched offline during Sensitive Session."),
        new(
            Id: TtsProviderPiper,
            DisplayName: "Piper TTS (Offline · ~60 MB/voice)",
            IsOnline: false,
            SupportsArabic: true,
            SupportsEnglish: true,
            SizeHint: "~60 MB/voice",
            ArabicDisabledTag: "",
            Description: "Fast local ONNX neural TTS running offline via RAM stdout PCM (Arabic Fusha/Jordanian + English)."),
        new(
            Id: TtsProviderKokoro,
            DisplayName: "Kokoro-82M (Offline · English Only)",
            IsOnline: false,
            SupportsArabic: false,
            SupportsEnglish: true,
            SizeHint: "~119 MB pack",
            ArabicDisabledTag: "English Only",
            Description: "Studio-quality offline English TTS — one download unlocks all Kokoro English voices."),
        new(
            Id: TtsProviderWindows,
            DisplayName: "Windows Built-in (Offline · 0 MB)",
            IsOnline: false,
            SupportsArabic: true,
            SupportsEnglish: true,
            SizeHint: "0 MB",
            ArabicDisabledTag: "",
            Description: "Built-in Windows OneCore offline speech fallback with zero downloads.")
    ];

    public static IReadOnlyList<TtsVoiceDescriptor> TtsVoices { get; } =
    [
        // Edge Neural — Arabic
        new(TtsProviderEdge, "ar-EG-SalmaNeural", "Salma (Egyptian Arabic · Female)", "ar", "Egyptian", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "ar-EG-ShakirNeural", "Shakir (Egyptian Arabic · Male)", "ar", "Egyptian", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "ar-SA-ZariyahNeural", "Zariyah (Saudi Arabic · Female)", "ar", "Gulf", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "ar-SA-HamedNeural", "Hamed (Saudi Arabic · Male)", "ar", "Gulf", 0, Array.Empty<ModelArtifactSpec>()),

        // Edge Neural — English
        new(TtsProviderEdge, "en-US-AndrewMultilingualNeural", "Andrew Multilingual (US · Male)", "en", "US", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "en-US-AriaNeural", "Aria (US · Female)", "en", "US", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "en-US-GuyNeural", "Guy (US · Male)", "en", "US", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderEdge, "en-GB-SoniaNeural", "Sonia (UK · Female)", "en", "UK", 0, Array.Empty<ModelArtifactSpec>()),

        // Piper Offline — Arabic (Fusha/Jordanian)
        new(
            TtsProviderPiper,
            "ar_JO-kareem-medium",
            "Kareem (Arabic Fusha/Jordanian · Offline)",
            "ar",
            "Fusha / Jordanian",
            63_228_068,
            [
                new("ar_JO-kareem-medium.onnx", "ar_JO-kareem-medium.onnx",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/ar/ar_JO/kareem/medium/ar_JO-kareem-medium.onnx",
                    "4b8adef5312e5fce20abb2b10a2426f423b83a662e1dbb32aa12127a4af38bca",
                    63_221_984, "tts\\piper\\voices"),
                new("ar_JO-kareem-medium.onnx.json", "ar_JO-kareem-medium.onnx.json",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/ar/ar_JO/kareem/medium/ar_JO-kareem-medium.onnx.json",
                    "09f4f2134f392f7bd006708252bead7e0b836c51d368df0133dbd0f8efce3f22",
                    6_084, "tts\\piper\\voices")
            ],
            UpstreamPreviewUrl: "https://huggingface.co/rhasspy/piper-voices/resolve/main/ar/ar_JO/kareem/medium/samples/speaker_0.mp3",
            PreviewPackEntryName: "piper_ar_JO-kareem-medium.mp3"),

        // Piper Offline — English
        new(
            TtsProviderPiper,
            "en_US-lessac-medium",
            "Lessac (US English · Female · Offline)",
            "en",
            "US",
            63_206_179,
            [
                new("en_US-lessac-medium.onnx", "en_US-lessac-medium.onnx",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/lessac/medium/en_US-lessac-medium.onnx",
                    "5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f",
                    63_201_294, "tts\\piper\\voices"),
                new("en_US-lessac-medium.onnx.json", "en_US-lessac-medium.onnx.json",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/lessac/medium/en_US-lessac-medium.onnx.json",
                    "efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0",
                    4_885, "tts\\piper\\voices")
            ],
            UpstreamPreviewUrl: "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/lessac/medium/samples/speaker_0.mp3",
            PreviewPackEntryName: "piper_en_US-lessac-medium.mp3"),
        new(
            TtsProviderPiper,
            "en_US-amy-medium",
            "Amy (US English · Female · Offline)",
            "en",
            "US",
            63_228_273,
            [
                new("en_US-amy-medium.onnx", "en_US-amy-medium.onnx",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/amy/medium/en_US-amy-medium.onnx",
                    "cf9ccdec59f05adee47173f6fb4d89e8b0c5f30c178748d2572fe4efd1d2724c",
                    63_221_984, "tts\\piper\\voices"),
                new("en_US-amy-medium.onnx.json", "en_US-amy-medium.onnx.json",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/amy/medium/en_US-amy-medium.onnx.json",
                    "27490c2197e3e7b566b051fc0b1dae21200e72b44c209731419effdbbe0789e5",
                    6_289, "tts\\piper\\voices")
            ],
            UpstreamPreviewUrl: "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/amy/medium/samples/speaker_0.mp3",
            PreviewPackEntryName: "piper_en_US-amy-medium.mp3"),
        new(
            TtsProviderPiper,
            "en_US-ryan-medium",
            "Ryan (US English · Male · Offline)",
            "en",
            "US",
            63_228_366,
            [
                new("en_US-ryan-medium.onnx", "en_US-ryan-medium.onnx",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/ryan/medium/en_US-ryan-medium.onnx",
                    "33b53106e049f68a51f014e4fa10bf5a04e0f7d6668692dc05228cc4554c1d71",
                    63_221_984, "tts\\piper\\voices"),
                new("en_US-ryan-medium.onnx.json", "en_US-ryan-medium.onnx.json",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/ryan/medium/en_US-ryan-medium.onnx.json",
                    "d29061675e660113d51f81650e922134d94cab750271f9ce2bcb05121f925a60",
                    6_382, "tts\\piper\\voices")
            ],
            UpstreamPreviewUrl: "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/ryan/medium/samples/speaker_0.mp3",
            PreviewPackEntryName: "piper_en_US-ryan-medium.mp3"),
        new(
            TtsProviderPiper,
            "en_GB-alan-medium",
            "Alan (UK English · Male · Offline)",
            "en",
            "UK",
            63_228_235,
            [
                new("en_GB-alan-medium.onnx", "en_GB-alan-medium.onnx",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_GB/alan/medium/en_GB-alan-medium.onnx",
                    "149984ff0aedb53d9d5a0051f5ce5d0532bca5237d7a8f16ec624d4d98904dd1",
                    63_221_984, "tts\\piper\\voices"),
                new("en_GB-alan-medium.onnx.json", "en_GB-alan-medium.onnx.json",
                    "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_GB/alan/medium/en_GB-alan-medium.onnx.json",
                    "7031e69a78c5341023de991664157704abc5c2e1e8068cdf0e91c7338fcfe685",
                    6_251, "tts\\piper\\voices")
            ],
            UpstreamPreviewUrl: "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_GB/alan/medium/samples/speaker_0.mp3",
            PreviewPackEntryName: "piper_en_GB-alan-medium.mp3"),

        // Kokoro-82M Offline — English Only (single shared model pack unlocks all English speakers)
        new(TtsProviderKokoro, "af_heart", "Heart (US · Female · Kokoro)", "en", "US", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_af_heart.mp3"),
        new(TtsProviderKokoro, "af_bella", "Bella (US · Female · Kokoro)", "en", "US", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_af_bella.mp3"),
        new(TtsProviderKokoro, "af_sarah", "Sarah (US · Female · Kokoro)", "en", "US", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_af_sarah.mp3"),
        new(TtsProviderKokoro, "am_adam", "Adam (US · Male · Kokoro)", "en", "US", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_am_adam.mp3"),
        new(TtsProviderKokoro, "am_michael", "Michael (US · Male · Kokoro)", "en", "US", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_am_michael.mp3"),
        new(TtsProviderKokoro, "bf_emma", "Emma (UK · Female · Kokoro)", "en", "UK", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_bf_emma.mp3"),
        new(TtsProviderKokoro, "bm_george", "George (UK · Male · Kokoro)", "en", "UK", 103_248_205, Array.Empty<ModelArtifactSpec>(), PreviewPackEntryName: "kokoro_bm_george.mp3"),

        // Windows Built-in Offline Fallback
        new(TtsProviderWindows, "windows-ar-default", "Windows Arabic Voice (Built-in)", "ar", "System", 0, Array.Empty<ModelArtifactSpec>()),
        new(TtsProviderWindows, "windows-en-default", "Windows English Voice (Built-in)", "en", "System", 0, Array.Empty<ModelArtifactSpec>())
    ];

    public static SttModelTier? FindSttTier(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var norm = id.Trim().ToLowerInvariant();
        if (norm is "turbo" or "large-turbo" or "large-v3-turbo") norm = "large-v3-turbo-q5_0";
        else if (norm is "large" or "large-v3") norm = "large-v3-q5_0";
        else if (norm is "medium") norm = "medium-q5_0";
        else if (norm is "lite" or "small") norm = "small-q5_1";
        return SttTiers.FirstOrDefault(t => string.Equals(t.Id, norm, StringComparison.OrdinalIgnoreCase));
    }

    public static TtsProviderDescriptor? FindTtsProvider(string? providerId) =>
        string.IsNullOrWhiteSpace(providerId)
            ? null
            : TtsProviders.FirstOrDefault(p => string.Equals(p.Id, providerId.Trim(), StringComparison.OrdinalIgnoreCase));

    public static TtsVoiceDescriptor? FindTtsVoice(string? providerId, string? voiceId) =>
        string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(voiceId)
            ? null
            : TtsVoices.FirstOrDefault(v =>
                string.Equals(v.ProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(v.VoiceId, voiceId.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsProviderSelectableForLanguage(string? providerId, string languageCode)
    {
        var provider = FindTtsProvider(providerId);
        if (provider is null) return false;
        return languageCode.Trim().ToLowerInvariant() switch
        {
            "ar" => provider.SupportsArabic,
            "en" => provider.SupportsEnglish,
            _ => false
        };
    }

    public static IReadOnlyList<TtsVoiceDescriptor> GetVoicesForLanguage(string providerId, string languageCode)
    {
        var lang = languageCode.Trim().ToLowerInvariant();
        return TtsVoices
            .Where(v => string.Equals(v.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(v.LanguageCode, lang, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static string NormalizeSttLanguageMode(string? raw) =>
        (raw ?? SttModeMixed).Trim().ToLowerInvariant() switch
        {
            SttModeAuto => SttModeAuto,
            SttModeArabic or "arabic" => SttModeArabic,
            SttModeEnglish or "english" => SttModeEnglish,
            _ => SttModeMixed
        };

    public static string NormalizeTtsActivationMode(string? raw) =>
        (raw ?? TtsActivationVoiceOnly).Trim().ToLowerInvariant() switch
        {
            TtsActivationAlways => TtsActivationAlways,
            TtsActivationMuted or "off" => TtsActivationMuted,
            _ => TtsActivationVoiceOnly
        };

    public static string NormalizeTtsReplyLanguage(string? raw) =>
        (raw ?? TtsReplyMatch).Trim().ToLowerInvariant() switch
        {
            TtsReplyArabic or "arabic" => TtsReplyArabic,
            TtsReplyEnglish or "english" => TtsReplyEnglish,
            _ => TtsReplyMatch
        };

    public static string NormalizeTtsStyle(string? raw) =>
        (raw ?? TtsStyleConcise).Trim().ToLowerInvariant() switch
        {
            TtsStyleNarrate => TtsStyleNarrate,
            TtsStyleFull => TtsStyleFull,
            _ => TtsStyleConcise
        };

    public static double ClampSpeechRate(double rate) => Math.Clamp(rate, 0.8, 1.3);

    /// <summary>
    /// Resolves the active Whisper STT model file path:
    /// 1) Preferred tier inside %LOCALAPPDATA%\AntigravityDesktopPilot\models\stt\
    /// 2) Preferred tier inside legacy vendor\whisper-models\ (app base dir or repo root)
    /// 3) Fallback to any other already-installed STT tier (preferring recommended order) so existing installs keep working.
    /// Returns null when preferredModelId == "none" or no model is installed.
    /// </summary>
    public static (string? Path, SttModelTier? Tier) ResolveBestAvailableSttModel(
        string? preferredModelId,
        string? modelsRoot = null,
        string? appBaseDir = null)
    {
        var preferred = FindSttTier(preferredModelId) ?? FindSttTier(DefaultSttModelId);
        if (preferred is not null && preferred.IsNoneOption)
            return (null, preferred);

        var sttDir = GetSttDirectory(modelsRoot);
        var legacyDirs = BuildLegacyWhisperDirs(appBaseDir);

        if (preferred is not null)
        {
            var found = FindFileInDirs(preferred.FileName, sttDir, legacyDirs);
            if (found is not null)
                return (found, preferred);
        }

        // Fall back to any installed tier in catalog preference order
        foreach (var tier in SttTiers)
        {
            if (tier.IsNoneOption || string.IsNullOrWhiteSpace(tier.FileName)) continue;
            var found = FindFileInDirs(tier.FileName, sttDir, legacyDirs);
            if (found is not null)
                return (found, tier);
        }

        return (null, preferred);
    }

    public static IReadOnlyList<SttModelTier> GetInstalledSttTiers(string? modelsRoot = null, string? appBaseDir = null)
    {
        var sttDir = GetSttDirectory(modelsRoot);
        var legacyDirs = BuildLegacyWhisperDirs(appBaseDir);
        var installed = new List<SttModelTier>();
        foreach (var tier in SttTiers)
        {
            if (tier.IsNoneOption || string.IsNullOrWhiteSpace(tier.FileName)) continue;
            if (FindFileInDirs(tier.FileName, sttDir, legacyDirs) is not null)
                installed.Add(tier);
        }
        return installed;
    }

    private static string[] BuildLegacyWhisperDirs(string? appBaseDir)
    {
        var baseDir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
        var list = new List<string> { Path.Combine(baseDir, "vendor", "whisper-models") };
        try
        {
            var repoLegacy = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "vendor", "whisper-models"));
            if (!string.Equals(repoLegacy, list[0], StringComparison.OrdinalIgnoreCase))
                list.Add(repoLegacy);
        }
        catch { }
        return list.ToArray();
    }

    private static string? FindFileInDirs(string fileName, string primaryDir, string[] legacyDirs)
    {
        var primary = Path.Combine(primaryDir, fileName);
        if (File.Exists(primary)) return primary;
        foreach (var dir in legacyDirs)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static string GetPreviewClipFileName(string providerId, string voiceId) =>
        $"{providerId.Trim().ToLowerInvariant()}_{voiceId.Trim()}.mp3";

    public static string GetEmbeddedPreviewResourceName(string providerId, string voiceId) =>
        $"DesktopPilot.VoicePreviews.{GetPreviewClipFileName(providerId, voiceId)}";

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes >= 1_073_741_824L) return $"{bytes / 1_073_741_824.0:0.00} GB";
        if (bytes >= 1_048_576L) return $"{bytes / 1_048_576.0:0.0} MB";
        return $"{bytes / 1024.0:0.0} KB";
    }
}
