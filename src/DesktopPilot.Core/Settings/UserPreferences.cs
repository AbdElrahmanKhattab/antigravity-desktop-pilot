using System.Text.Json;
using System.Text.Json.Nodes;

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
            return JsonSerializer.Deserialize<UserPreferences>(json, JsonOpts) ?? new UserPreferences();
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

    public void MergeEnableAutoUpdateCheck(bool enabled)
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

        root["EnableAutoUpdateCheck"] = enabled;

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, root.ToJsonString(JsonOpts));
        File.Move(tempPath, _filePath, overwrite: true);
    }
}
