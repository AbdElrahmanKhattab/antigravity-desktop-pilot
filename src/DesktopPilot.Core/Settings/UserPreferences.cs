using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.Core.Settings;

public sealed record UserPreferences
{
    public string SelectedModel { get; init; } = "gemini-4-hydrogen-medium";
    public bool VisualFallbackEnabled { get; init; } = true;
    public bool BringLaunchedAppsToFront { get; init; } = true;
    public bool EnableWindowsToasts { get; init; } = true;
    public bool EnableAutoUpdateCheck { get; init; } = true;
    public double? OrbLeft { get; init; }
    public double? OrbTop { get; init; }
    public long SessionTokenWarningThreshold { get; init; } = 120_000;
    public bool AdhdModeEnabled { get; init; }
    public string HudAccentHex { get; init; } = "#38BDF8";
    // Default OFF due to Antigravity CLI custom-agent quota multiplier bug (#1890); opt-in via settings or PILOT_CUSTOM_AGENT=1.
    public bool UseMinimalCustomAgent { get; init; }

    // Voice Input (STT — flexible; default 'en', also supports 'auto', 'mixed', 'ar')
    public string SelectedSttModelId { get; init; } = VoiceModelCatalog.DefaultSttModelId;
    public string SttLanguageMode { get; init; } = VoiceModelCatalog.SttModeEnglish;

    // Voice Output (Fast English-Only TTS Companion)
    public string TtsActivationMode { get; init; } = VoiceModelCatalog.TtsActivationVoiceOnly;
    public string EnglishTtsProviderId { get; init; } = VoiceModelCatalog.DefaultEnglishTtsProviderId;
    public string EnglishVoiceId { get; init; } = VoiceModelCatalog.DefaultEnglishVoiceId;
    public double TtsSpeechRate { get; init; } = 1.0;
    public string TtsReplyLanguage { get; init; } = VoiceModelCatalog.TtsReplyEnglish;
    public string TtsStyle { get; init; } = VoiceModelCatalog.TtsStyleConcise;

    // Hands-Free Echo Guard & Ambient Wake Gate
    public bool AllowVoiceBargeInWhileSpeaking { get; init; }
    public string WakeWords { get; init; } = "بايلوت,يا بايلوت,pilot,hey pilot,antigravity";
}

public sealed class UserPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;

    public UserPreferencesStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "settings.json");
    }

    public string FilePath => _filePath;

    public UserPreferences Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return new UserPreferences();
            var json = File.ReadAllText(_filePath);
            var loaded = JsonSerializer.Deserialize<UserPreferences>(json, JsonOpts) ?? new UserPreferences();
            var (normProvider, normVoice) = VoiceModelCatalog.NormalizeEnglishTtsSelection(
                loaded.EnglishTtsProviderId,
                loaded.EnglishVoiceId);
            return loaded with
            {
                SttLanguageMode = VoiceModelCatalog.NormalizeSttLanguageMode(loaded.SttLanguageMode),
                TtsActivationMode = VoiceModelCatalog.NormalizeTtsActivationMode(loaded.TtsActivationMode),
                EnglishTtsProviderId = normProvider,
                EnglishVoiceId = normVoice,
                TtsReplyLanguage = VoiceModelCatalog.NormalizeTtsReplyLanguage(loaded.TtsReplyLanguage),
                TtsStyle = VoiceModelCatalog.NormalizeTtsStyle(loaded.TtsStyle),
                TtsSpeechRate = VoiceModelCatalog.ClampSpeechRate(loaded.TtsSpeechRate)
            };
        }
        catch
        {
            return new UserPreferences();
        }
    }

    public void Save(UserPreferences prefs)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(prefs, JsonOpts));
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public void MergePreferences(Action<JsonObject> mutator)
    {
        JsonObject root;
        try
        {
            if (File.Exists(_filePath))
                root = JsonNode.Parse(File.ReadAllText(_filePath)) as JsonObject ?? new JsonObject();
            else
                root = new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        mutator(root);

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, root.ToJsonString(JsonOpts));
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public void MergeEnableAutoUpdateCheck(bool enabled) =>
        MergePreferences(root => root["EnableAutoUpdateCheck"] = enabled);
}
