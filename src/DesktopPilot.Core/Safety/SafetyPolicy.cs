using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DesktopPilot.Core.Privacy;

namespace DesktopPilot.Core.Safety;

public sealed record ToolValidationResult(
    bool Allowed,
    string? BlockReason = null,
    bool RequiresConfirmation = false,
    string? ConfirmationReason = null,
    bool IsForegroundOnlyConfirmation = false);

public sealed class SafetyPolicy
{
    public const string ExpectedNexusSha256 = "9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715";

    private static readonly HashSet<string> DefaultAllowedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "window", "look", "act", "launch", "memory_read", "memory_save", "key_burst", "repeat_until",
        "screen_write", "screen_clear", "pilot_cursor", "speak"
    };

    private static readonly HashSet<string> AllowedCursorActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "move", "point", "circle", "click", "hide"
    };

    public static readonly HashSet<string> AllowedBurstKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "up", "down", "left", "right", "space", "tab", "pageup", "pagedown", "home", "end", "w", "a", "s", "d"
    };

    private static readonly HashSet<string> AllowedWindowActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "restore", "minimize", "maximize", "close", "bottom", "front", "move", "resize"
    };

    private static readonly HashSet<string> BlockedInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
        "wscript", "wscript.exe", "cscript", "cscript.exe", "mshta", "mshta.exe",
        "regedit", "regedit.exe", "bash", "bash.exe", "wsl", "wsl.exe",
        "python", "python.exe", "python3", "node", "node.exe"
    };

    private static readonly HashSet<string> SafeLaunchApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad", "notepad.exe", "chrome", "chrome.exe", "google chrome",
        "brave", "brave.exe", "brave browser",
        "firefox", "firefox.exe",
        "msedge", "msedge.exe", "microsoft edge", "calc", "calc.exe",
        "mspaint", "mspaint.exe", "explorer", "explorer.exe",
        "microsoft store", "store", "settings",
        "capcut", "capcut.exe", "code", "code.exe",
        "winword", "winword.exe", "excel", "excel.exe", "powerpnt", "powerpnt.exe",
        "taskmgr", "taskmgr.exe", "snippingtool", "snippingtool.exe",
        "spotify", "spotify.exe", "discord", "discord.exe",
        "vlc", "vlc.exe", "telegram", "telegram.exe",
        "whatsapp", "whatsapp.exe", "obs64", "obs64.exe", "figma", "figma.exe"
    };

    private static readonly string[] SensitiveKeywords =
    [
        "1password", "bitwarden", "keepass", "lastpass", "dashlane", "proton pass",
        "credential", "uac", "consent.exe", "lockapp", "bank", "banking", "paypal",
        "stripe", "checkout", "payment", ".env", "secrets", "password manager"
    ];

    private static readonly TimeSpan KeywordRegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex CamelBoundaryLowerToUpper = new(@"([\p{Ll}\p{Nd}])([\p{Lu}])", RegexOptions.Compiled, KeywordRegexTimeout);
    private static readonly Regex CamelBoundaryAcronymToWord = new(@"([\p{Lu}]+)([\p{Lu}][\p{Ll}])", RegexOptions.Compiled, KeywordRegexTimeout);

    private static readonly string[] EnglishIrreversibleKeywords =
    [
        "send", "delete", "remove", "pay", "purchase", "buy", "submit order",
        "publish", "install", "uninstall", "format", "transfer", "confirm order", "checkout", "check out"
    ];

    private static readonly string[] ArabicIrreversibleStems =
    [
        "ارسل", "ارسال", "حذف", "احذف", "امسح", "مسح", "دفع", "ادفع",
        "شراء", "اشتر", "اشتري", "نشر", "انشر", "تثبيت", "ثبت",
        "تحويل", "تاكيد", "ازالة", "ازاله", "ازالت", "ازل"
    ];

    private static readonly (string Keyword, Regex Pattern)[] IrreversibleMatchers = BuildIrreversibleMatchers();

    private static readonly HashSet<string> TextEntryKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "typetext", "type", "setvalue"
    };

    private static readonly HashSet<string> SubmitClickKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "double_click", "doubleclick", "dblclick", "invoke"
    };

    private static readonly HashSet<string> SubmitKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "ctrl+enter", "alt+s"
    };

    private static readonly string[] ActionBearingStepFields =
    [
        "target", "selector", "option", "path", "name", "label", "key"
    ];

    private static readonly string[] ProseStepFields =
    [
        "text", "value"
    ];

    public static readonly HashSet<string> SensitiveBlockedKeyChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+tab", "alt+shift+tab", "ctrl+tab", "ctrl+shift+tab",
        "ctrl+n", "ctrl+t", "ctrl+w", "ctrl+l", "alt+d", "f6",
        "alt+f4", "win", "lwin", "rwin", "ctrl+shift+n", "ctrl+shift+t",
        "ctrl+f4", "alt+esc", "ctrl+esc"
    };

    public bool AllowImages { get; set; }
    public bool AllowForeground { get; set; }
    public bool AllowGuardedVisualFallback { get; set; }
    public bool AllowGuardedForeground { get; set; }
    public int MaxImagesPerTurn { get; set; } = 2;

    public const string McpToolTitlePrefix = "MCP Tool ";

    public static IReadOnlySet<string> DefaultAllowedToolNames => DefaultAllowedTools;

    public IReadOnlySet<string> AllowedTools => DefaultAllowedTools;

    public static bool IsPilotMcpToolTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || !title.StartsWith(McpToolTitlePrefix, StringComparison.Ordinal))
            return false;
        var toolName = title[McpToolTitlePrefix.Length..];
        return DefaultAllowedTools.Contains(toolName);
    }

    public static bool VerifyEngineSha256(string exePath, string expectedHex = ExpectedNexusSha256)
    {
        if (!File.Exists(exePath)) return false;
        using var fs = File.OpenRead(exePath);
        var hash = SHA256.HashData(fs);
        var actualHex = Convert.ToHexStringLower(hash);
        return string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSensitiveWindow(string? title, string? processName)
    {
        var combined = $"{title ?? ""} {processName ?? ""}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(combined)) return false;
        foreach (var kw in SensitiveKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public ToolValidationResult ValidateToolCall(string toolName, JsonObject? args, int imagesUsedThisTurn = 0)
    {
        if (!DefaultAllowedTools.Contains(toolName))
        {
            return new ToolValidationResult(false, $"Tool '{toolName}' is blocked by DesktopPilot allowlist.");
        }

        if (args is null)
        {
            return toolName.Equals("windows", StringComparison.OrdinalIgnoreCase) ||
                   toolName.Equals("screen_clear", StringComparison.OrdinalIgnoreCase)
                ? new ToolValidationResult(true)
                : new ToolValidationResult(false, $"Tool '{toolName}' requires arguments.");
        }

        var confirmReasons = new List<string>();
        bool fgConfirmTriggered = false;

        if (args["foreground"] is JsonValue fg && fg.TryGetValue<bool>(out var fgVal) && fgVal)
        {
            if (!AllowForeground && !AllowGuardedForeground)
                return new ToolValidationResult(false, "foreground=true is blocked by SafetyPolicy.");
            if (!AllowForeground && AllowGuardedForeground)
            {
                fgConfirmTriggered = true;
                confirmReasons.Add("Allow temporary foreground mouse/keyboard control for this step?");
            }
        }

        bool requestsImage =
            (args["image"] is JsonValue img && img.TryGetValue<bool>(out var imgVal) && imgVal) ||
            (args["capture_screenshot"] is JsonValue cs && cs.TryGetValue<bool>(out var csVal) && csVal) ||
            IsImageMode(args["show"]?.GetValue<string?>()) ||
            IsImageMode(args["then"]?.GetValue<string?>());

        if (requestsImage)
        {
            if (!AllowImages && !AllowGuardedVisualFallback)
            {
                if (args["image"] is JsonValue i2 && i2.TryGetValue<bool>(out var iv2) && iv2)
                    return new ToolValidationResult(false, "image=true is blocked when AllowImages=false.");
                if (args["capture_screenshot"] is JsonValue cs2 && cs2.TryGetValue<bool>(out var csv2) && csv2)
                    return new ToolValidationResult(false, "capture_screenshot=true is blocked when AllowImages=false.");
                var badMode = IsImageMode(args["show"]?.GetValue<string?>())
                    ? args["show"]?.GetValue<string?>()
                    : args["then"]?.GetValue<string?>();
                return new ToolValidationResult(false, $"Image mode ('{badMode}') is blocked when AllowImages=false.");
            }

            if (!AllowImages && AllowGuardedVisualFallback && imagesUsedThisTurn >= MaxImagesPerTurn)
            {
                confirmReasons.Add($"Visual fallback image budget ({MaxImagesPerTurn}/turn) reached. Allow another screenshot?");
            }
        }

        if (toolName.Equals("window", StringComparison.OrdinalIgnoreCase))
        {
            var action = (args["action"]?.GetValue<string?>() ?? "").Trim();
            if (string.IsNullOrWhiteSpace(action) || !AllowedWindowActions.Contains(action))
                return new ToolValidationResult(false, $"window requires a valid 'action' ({string.Join(", ", AllowedWindowActions)}).");

            if (action.Equals("close", StringComparison.OrdinalIgnoreCase))
                confirmReasons.Add($"Close window '{args["window"] ?? args["hwnd"]}'?");
        }
        else if (toolName.Equals("launch", StringComparison.OrdinalIgnoreCase))
        {
            var app = (args["app"]?.GetValue<string?>() ?? "").Trim();
            if (string.IsNullOrWhiteSpace(app))
                return new ToolValidationResult(false, "launch requires a non-empty 'app' parameter.");

            var exeName = Path.GetFileName(app);
            if (BlockedInterpreters.Contains(app) || BlockedInterpreters.Contains(exeName))
                return new ToolValidationResult(false, $"Launching shell/interpreter '{app}' is blocked by SafetyPolicy.");

            if (app.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                app.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            {
                bool noArgs = args["args"] is null ||
                    (args["args"] is JsonValue s && string.IsNullOrWhiteSpace(s.GetValue<string?>()));
                if (!noArgs)
                    return new ToolValidationResult(false, "URI launch cannot take extra args.");
                return BuildResult(confirmReasons, fgConfirmTriggered);
            }

            if (IsUnsafeUriScheme(app))
                return new ToolValidationResult(false, $"Unsafe URI scheme in launch: '{app}'.");

            if (args["args"] is JsonArray launchArgs)
            {
                foreach (var a in launchArgs)
                {
                    var s = a?.GetValue<string?>()?.Trim() ?? "";
                    if (IsUnsafeUriScheme(s))
                        return new ToolValidationResult(false, $"Unsafe URI scheme in launch args: '{s}'.");
                }
            }
            else if (args["args"] is JsonValue av && av.TryGetValue<string>(out var singleArg))
            {
                if (IsUnsafeUriScheme(singleArg.Trim()))
                    return new ToolValidationResult(false, $"Unsafe URI scheme in launch args: '{singleArg.Trim()}'.");
            }

            bool isSafeKnown = SafeLaunchApps.Contains(app) || SafeLaunchApps.Contains(exeName);
            if (!isSafeKnown)
                confirmReasons.Add($"Launch unlisted app '{app}'?");
        }
        else if (toolName.Equals("act", StringComparison.OrdinalIgnoreCase))
        {
            if (args["steps"] is not JsonArray steps || steps.Count == 0)
                return new ToolValidationResult(false, "act requires a non-empty 'steps' array.");

            bool topLevelHasScreenshotId = !string.IsNullOrWhiteSpace(args["screenshotId"]?.GetValue<string?>());
            bool batchHasSubmitIntent = BatchHasSubmitIntent(steps);

            foreach (var item in steps)
            {
                if (item is not JsonObject step)
                    return new ToolValidationResult(false, "Each step in act must be an object.");

                bool hasCoords = step.ContainsKey("x") || step.ContainsKey("y");
                bool hasSemantic = step.ContainsKey("target") || step.ContainsKey("selector");
                if (hasCoords && !hasSemantic)
                {
                    bool stepHasScreenshotId = !string.IsNullOrWhiteSpace(step["screenshotId"]?.GetValue<string?>());
                    bool visualEnabled = AllowImages || AllowGuardedVisualFallback;
                    if (!visualEnabled || !(stepHasScreenshotId || topLevelHasScreenshotId))
                    {
                        return new ToolValidationResult(false, "Coordinate-only steps without semantic target/selector or grounded screenshotId are blocked.");
                    }
                }

                bool includeProse = !IsTextEntryStep(step) || batchHasSubmitIntent;
                if (TryMatchIrreversibleKeyword(step, includeProse, out var matchedKw))
                {
                    confirmReasons.Add($"Irreversible/external keyword detected in step: '{matchedKw}'");
                }
            }
        }
        else if (toolName.Equals("memory_read", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(args["app"]?.GetValue<string?>()))
                return new ToolValidationResult(false, "memory_read requires a non-empty 'app' parameter.");
        }
        else if (toolName.Equals("memory_save", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(args["app"]?.GetValue<string?>()) ||
                string.IsNullOrWhiteSpace(args["workflow"]?.GetValue<string?>()) ||
                string.IsNullOrWhiteSpace(args["body"]?.GetValue<string?>()))
            {
                return new ToolValidationResult(false, "memory_save requires non-empty 'app', 'workflow', and 'body' parameters.");
            }
        }
        else if (toolName.Equals("key_burst", StringComparison.OrdinalIgnoreCase) ||
                 toolName.Equals("repeat_until", StringComparison.OrdinalIgnoreCase))
        {
            bool isRepeat = toolName.Equals("repeat_until", StringComparison.OrdinalIgnoreCase);
            long? hwndVal = TryGetNumeric(args["hwnd"]) ?? TryGetNumeric(args["window"]);
            if (hwndVal is null || hwndVal <= 0)
                return new ToolValidationResult(false, $"{toolName} requires a valid numeric 'window' or 'hwnd'.");

            if (args["keys"] is not JsonArray keysArr || keysArr.Count == 0 || keysArr.Count > (isRepeat ? 20 : 40))
                return new ToolValidationResult(false, $"{toolName} requires 'keys' array with 1..{(isRepeat ? 20 : 40)} safe keys.");

            foreach (var k in keysArr)
            {
                var ks = k?.GetValue<string?>()?.Trim() ?? "";
                if (!AllowedBurstKeys.Contains(ks))
                    return new ToolValidationResult(false, $"Key '{ks}' is not allowed in {toolName}. Allowed: {string.Join(", ", AllowedBurstKeys)}.");
            }

            if (isRepeat && string.IsNullOrWhiteSpace(args["query"]?.GetValue<string?>()))
                return new ToolValidationResult(false, "repeat_until requires a non-empty 'query' string for narrow verification.");

            if (!AllowForeground && !AllowGuardedForeground)
                return new ToolValidationResult(false, $"{toolName} requires foreground permission.");

            if (!AllowForeground && AllowGuardedForeground && !fgConfirmTriggered)
            {
                fgConfirmTriggered = true;
                confirmReasons.Add($"Allow fast keyboard burst ({toolName}) on this window?");
            }
        }
        else if (toolName.Equals("screen_write", StringComparison.OrdinalIgnoreCase))
        {
            var text = args["text"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(text))
                return new ToolValidationResult(false, "screen_write requires a non-empty 'text' string.");
            if (text.Length > 1200)
                return new ToolValidationResult(false, "screen_write text exceeds 1200 characters.");
        }
        else if (toolName.Equals("speak", StringComparison.OrdinalIgnoreCase))
        {
            var text = args["text"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(text))
                return new ToolValidationResult(false, "speak requires a non-empty 'text' string.");
            if (text.Length > 600)
                return new ToolValidationResult(false, "speak text exceeds 600 characters.");
        }
        else if (toolName.Equals("pilot_cursor", StringComparison.OrdinalIgnoreCase))
        {
            var action = (args["action"]?.GetValue<string?>() ?? "move").Trim();
            if (!AllowedCursorActions.Contains(action))
                return new ToolValidationResult(false, $"pilot_cursor action must be one of: {string.Join(", ", AllowedCursorActions)}.");

            if (!action.Equals("hide", StringComparison.OrdinalIgnoreCase))
            {
                bool hasCoords = TryGetNumeric(args["x"]).HasValue && TryGetNumeric(args["y"]).HasValue;
                bool hasTarget = !string.IsNullOrWhiteSpace(args["target"]?.ToJsonString().Trim('"'));
                if (!hasCoords && !hasTarget)
                    return new ToolValidationResult(false, "pilot_cursor requires numeric 'x' and 'y' coordinates or a semantic 'target' from look.");
            }
        }

        return BuildResult(confirmReasons, fgConfirmTriggered);
    }

    public static bool IsBlockedSensitiveKeyChord(string? keySpec)
    {
        if (string.IsNullOrWhiteSpace(keySpec)) return false;
        var norm = string.Join("+", keySpec
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()));

        if (SensitiveBlockedKeyChords.Contains(norm)) return true;
        return norm.StartsWith("win+", StringComparison.Ordinal) ||
               norm.Contains("+win", StringComparison.Ordinal) ||
               norm.Contains("lwin", StringComparison.Ordinal) ||
               norm.Contains("rwin", StringComparison.Ordinal);
    }

    public ToolValidationResult ValidateSensitiveToolCall(string toolName, JsonObject? args, SensitiveScope scope, int imagesUsedThisTurn = 0)
    {
        if (toolName.Equals("launch", StringComparison.OrdinalIgnoreCase) ||
            toolName.Equals("memory_save", StringComparison.OrdinalIgnoreCase) ||
            toolName.Equals("key_burst", StringComparison.OrdinalIgnoreCase) ||
            toolName.Equals("repeat_until", StringComparison.OrdinalIgnoreCase))
        {
            return new ToolValidationResult(false, $"Tool '{toolName}' is denied during Sensitive Session.");
        }

        if (toolName.Equals("window", StringComparison.OrdinalIgnoreCase) && args is not null)
        {
            var reqWin = TryGetNumeric(args["hwnd"]) ?? TryGetNumeric(args["window"]);
            if (reqWin.HasValue && reqWin.Value != scope.Hwnd)
                return new ToolValidationResult(false, "window tool can only target the active Sensitive Session window.");
            if (!reqWin.HasValue && args["window"] is not null)
                return new ToolValidationResult(false, "window tool cannot target other windows by name during Sensitive Session.");
        }

        if ((toolName.Equals("look", StringComparison.OrdinalIgnoreCase) ||
             toolName.Equals("act", StringComparison.OrdinalIgnoreCase)) &&
            args is not null && !scope.AllowImages)
        {
            var show = args["show"]?.GetValue<string?>();
            var then = args["then"]?.GetValue<string?>();
            if (IsImageMode(show) || IsImageMode(then) ||
                (args["image"] is JsonValue iv && iv.TryGetValue<bool>(out var ib) && ib) ||
                (args["capture_screenshot"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb))
            {
                return new ToolValidationResult(false, "Images/screenshots are denied in this Sensitive Session.");
            }
        }

        if (toolName.Equals("act", StringComparison.OrdinalIgnoreCase) && args?["steps"] is JsonArray steps)
        {
            foreach (var item in steps)
            {
                if (item is not JsonObject step) continue;
                var key = step["key"]?.GetValue<string?>();
                if (IsBlockedSensitiveKeyChord(key))
                    return new ToolValidationResult(false, $"Key/shortcut '{key}' is blocked in Sensitive Session to prevent scope escape.");
            }
        }

        return ValidateToolCall(toolName, args, imagesUsedThisTurn);
    }

    private static long? TryGetNumeric(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<long>(out var l)) return l;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
        return null;
    }

    private static ToolValidationResult BuildResult(List<string> confirmReasons, bool fgConfirmTriggered = false) =>
        confirmReasons.Count > 0
            ? new ToolValidationResult(
                true,
                RequiresConfirmation: true,
                ConfirmationReason: string.Join(" ", confirmReasons),
                IsForegroundOnlyConfirmation: fgConfirmTriggered && confirmReasons.Count == 1)
            : new ToolValidationResult(true);

    private static bool IsUnsafeUriScheme(string s) =>
        s.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private static bool IsImageMode(string? mode) =>
        string.Equals(mode, "image", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "both", StringComparison.OrdinalIgnoreCase);

    private static (string Keyword, Regex Pattern)[] BuildIrreversibleMatchers()
    {
        var list = new List<(string, Regex)>(EnglishIrreversibleKeywords.Length + ArabicIrreversibleStems.Length);
        foreach (var kw in EnglishIrreversibleKeywords)
        {
            var rx = new Regex(
                $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(kw)}(?![\p{{L}}\p{{N}}_])",
                RegexOptions.Compiled | RegexOptions.IgnoreCase,
                KeywordRegexTimeout);
            list.Add((kw, rx));
        }

        foreach (var stem in ArabicIrreversibleStems)
        {
            var rx = new Regex(
                $@"(?<![\p{{L}}\p{{N}}_])(?:وال|بال|لل|فال|كال|ال|و|ف|ب|ك|ل)?{Regex.Escape(stem)}(?:ها|هم|هن|كم|كن|نا|ه|ك|ي)?(?![\p{{L}}\p{{N}}_])",
                RegexOptions.Compiled,
                KeywordRegexTimeout);
            list.Add((stem, rx));
        }

        return list.ToArray();
    }

    private static bool BatchHasSubmitIntent(JsonArray steps)
    {
        bool sawTextEntry = false;
        foreach (var item in steps)
        {
            if (item is not JsonObject step) continue;

            if (step["submit"] is JsonValue sv && sv.TryGetValue<bool>(out var sub) && sub)
                return true;

            var kind = GetStepKind(step);
            if (TextEntryKinds.Contains(kind))
            {
                sawTextEntry = true;
                continue;
            }

            if (!sawTextEntry) continue;

            if (SubmitClickKinds.Contains(kind))
                return true;

            if (kind.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("press", StringComparison.OrdinalIgnoreCase))
            {
                if (IsSubmitKeySpec(step["key"]?.GetValue<string?>()))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSubmitKeySpec(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return false;

        // 1. Canonicalize whole chord (strip spaces around '+', map modifier/key aliases)
        var compactChord = CanonicalizeKeyChord(rawKey);
        if (SubmitKeys.Contains(compactChord))
            return true;

        // 2. NexusWindows also executes space-separated key specs as key sequences
        //    (e.g., "ctrl + enter" -> ["ctrl", "+", "enter"] or "tab enter").
        foreach (var token in rawKey.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (SubmitKeys.Contains(CanonicalizeKeyChord(token)))
                return true;
        }
        return false;
    }

    private static string CanonicalizeKeyChord(string raw)
    {
        var parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return "";
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].ToLowerInvariant() switch
            {
                "control" or "lctrl" or "rctrl" or "lcontrol" or "rcontrol" => "ctrl",
                "lalt" or "ralt" or "menu" => "alt",
                "return" or "kp_enter" or "numpadenter" => "enter",
                var other => other
            };
        }
        return string.Join("+", parts);
    }

    private static bool IsTextEntryStep(JsonObject step) => TextEntryKinds.Contains(GetStepKind(step));

    private static string GetStepKind(JsonObject step) =>
        (step["kind"]?.GetValue<string?>() ?? step["action"]?.GetValue<string?>() ?? "").Trim();

    private static bool TryMatchIrreversibleKeyword(JsonObject step, bool includeProse, out string matchedKeyword)
    {
        var sb = new StringBuilder();
        foreach (var field in ActionBearingStepFields)
        {
            if (step.TryGetPropertyValue(field, out var node))
                AppendLeafStrings(node, sb);
        }

        if (includeProse)
        {
            foreach (var field in ProseStepFields)
            {
                if (step.TryGetPropertyValue(field, out var node))
                    AppendLeafStrings(node, sb);
            }
        }

        var normalized = NormalizeForIrreversibleCheck(sb.ToString());
        if (string.IsNullOrWhiteSpace(normalized))
        {
            matchedKeyword = "";
            return false;
        }

        foreach (var (kw, rx) in IrreversibleMatchers)
        {
            try
            {
                if (rx.IsMatch(normalized))
                {
                    matchedKeyword = kw;
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Fail-safe: continue checking remaining patterns.
            }
        }

        matchedKeyword = "";
        return false;
    }

    private static void AppendLeafStrings(JsonNode? node, StringBuilder sb)
    {
        if (node is null) return;
        if (node is JsonValue val && val.TryGetValue<string>(out var s))
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(s);
            }
            return;
        }
        if (node is JsonObject obj)
        {
            foreach (var kvp in obj)
                AppendLeafStrings(kvp.Value, sb);
            return;
        }
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
                AppendLeafStrings(item, sb);
        }
    }

    private static string NormalizeForIrreversibleCheck(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";

        // Split CamelCase / PascalCase boundaries before lowercasing so action-bearing
        // identifiers like DeleteButton or btnSendEmail match irreversible keywords.
        string split = input;
        try
        {
            split = CamelBoundaryLowerToUpper.Replace(split, "$1 $2");
            split = CamelBoundaryAcronymToWord.Replace(split, "$1 $2");
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep original input on timeout.
        }

        var sb = new StringBuilder(split.Length);
        foreach (char c in split)
        {
            // Split snake_case, kebab-case, dot, slash, and colon identifier separators
            if (c is '_' or '-' or '/' or '\\' or '.' or ':')
            {
                sb.Append(' ');
                continue;
            }
            // Strip Arabic diacritics (harakat) and tatweel
            if ((c >= '\u064B' && c <= '\u065F') || c == '\u0670' || c == '\u0640')
                continue;
            // Normalize Arabic alef forms so أرسل / إرسال / تأكيد / إزالة match consistently
            if (c is 'أ' or 'إ' or 'آ')
                sb.Append('ا');
            else
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
