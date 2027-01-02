namespace DesktopPilot.Core.Commands;

public enum SlashCommandKind
{
    None,
    Help,
    NewSession,
    ToggleSensitive,
    OpenQuota,
    OpenMemory,
    OpenSettings,
    CycleTtsMode,
    ToggleVisual,
    ToggleFocus,
    ToggleAutoAllow,
    ToggleHud,
    ToggleHandsFree,
    OpenLogs,
    ClearOutput
}

public static class SlashCommandRouter
{
    public const string HelpText =
        "Local Slash Commands (0 tokens, instant):\n" +
        "  /new        — Start a fresh ACP session\n" +
        "  /settings   — Open Voice, Models & Settings window\n" +
        "  /tts        — Cycle Speaking Voice mode (Auto / Always / Muted)\n" +
        "  /auto       — Toggle Auto-Allow for this session (skip prompts; E-Stop resets)\n" +
        "  /sensitive  — Start or end Sensitive Session (privacy mode)\n" +
        "  /quota      — Toggle live Gemini Quota & Model Analytics\n" +
        "  /memory     — Open App Memory Viewer\n" +
        "  /visual     — Toggle Guarded Visual Fallback (ON/OFF)\n" +
        "  /focus      — Toggle Bring Launched Apps to Front (ON/OFF)\n" +
        "  /hud        — Toggle optional Full-Page Neural Orb HUD\n" +
        "  /handsfree  — Toggle Hands-Free Continuous Voice Mode (RAM-only)\n" +
        "  /logs       — Open diagnostic error & audit logs folder\n" +
        "  /clear      — Clear output, on-screen text, and ghost cursor\n" +
        "  /help       — Show this help\n\n" +
        "Global Hotkeys:\n" +
        "  Ctrl+Shift+Space — Toggle Pill\n" +
        "  Alt+Shift+Space  — Push-to-Talk Voice (also interrupts speech)\n" +
        "  Ctrl+Alt+F12     — Emergency Stop (or ESC×2)\n" +
        "  Up / Down Arrow  — Prompt history (disabled in Sensitive Session)";

    public static SlashCommandKind TryParse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return SlashCommandKind.None;
        var trimmed = input.Trim();
        if (!trimmed.StartsWith('/')) return SlashCommandKind.None;

        var token = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        return token switch
        {
            "/help" or "/?" => SlashCommandKind.Help,
            "/new" or "/reset" => SlashCommandKind.NewSession,
            "/sensitive" or "/privacy" => SlashCommandKind.ToggleSensitive,
            "/quota" or "/usage" => SlashCommandKind.OpenQuota,
            "/memory" or "/mem" => SlashCommandKind.OpenMemory,
            "/settings" or "/voice" or "/models" => SlashCommandKind.OpenSettings,
            "/tts" or "/speak" or "/mute" => SlashCommandKind.CycleTtsMode,
            "/visual" => SlashCommandKind.ToggleVisual,
            "/focus" => SlashCommandKind.ToggleFocus,
            "/auto" or "/autoallow" or "/allow-session" => SlashCommandKind.ToggleAutoAllow,
            "/hud" or "/orb" => SlashCommandKind.ToggleHud,
            "/handsfree" or "/hf" => SlashCommandKind.ToggleHandsFree,
            "/logs" or "/errors" => SlashCommandKind.OpenLogs,
            "/clear" or "/cls" => SlashCommandKind.ClearOutput,
            _ => SlashCommandKind.None
        };
    }
}
