using System.Text;
using System.Text.RegularExpressions;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.Core.Memory;

public sealed record TurnToolTraceEntry(
    string ToolName,
    string? TargetApp,
    string? AppVersion,
    bool Succeeded,
    bool UsedVisionImage,
    bool UsedMouseBurst,
    IReadOnlyList<string> KeysOrShortcuts,
    IReadOnlyList<string> ActionSteps,
    string? ErrorOrGotcha = null);

public sealed record DistillationResult(
    string AppName,
    int SectionsUpdated,
    IReadOnlyList<string> UpdatedWorkflows,
    bool SkippedSensitive = false,
    bool SkippedNoSignal = false);

/// <summary>
/// Pure-C# post-turn trace analyzer that distills verified UI Maps, Playbooks, and Gotchas
/// into AppMemoryStore with zero extra LLM calls. Strictly skipped in Sensitive Session
/// and sanitizes all extracted snippets through RedactionEngine + SecretPattern.
/// </summary>
public static class AppMemoryDistiller
{
    private const int MaxShortcutsInUiMap = 12;
    private const int MaxStepsInPlaybook = 6;
    private const int MaxGotchas = 5;

    private static readonly HashSet<string> IgnoredPlainKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "up", "down", "left", "right", "w", "a", "s", "d", "space"
    };

    public static DistillationResult DistillAndSave(
        AppMemoryStore store,
        string? appName,
        string? appVersion,
        string? userPrompt,
        IReadOnlyList<TurnToolTraceEntry> trace,
        bool isSensitiveMode)
    {
        var safeApp = AppMemoryStore.NormalizeAppKey(appName);
        if (isSensitiveMode)
            return new DistillationResult(safeApp ?? "", 0, Array.Empty<string>(), SkippedSensitive: true);

        if (string.IsNullOrWhiteSpace(safeApp) ||
            SafetyPolicy.IsSensitiveWindow(safeApp, safeApp) ||
            trace is null || trace.Count == 0)
        {
            return new DistillationResult(safeApp ?? "", 0, Array.Empty<string>(), SkippedNoSignal: true);
        }

        // Require at least one meaningful desktop interaction (not just windows/memory/overlay)
        var meaningful = trace.Where(t =>
            t.ToolName.Equals("look", StringComparison.OrdinalIgnoreCase) ||
            t.ToolName.Equals("act", StringComparison.OrdinalIgnoreCase) ||
            t.ToolName.Equals("launch", StringComparison.OrdinalIgnoreCase) ||
            t.ToolName.Equals("key_burst", StringComparison.OrdinalIgnoreCase) ||
            t.ToolName.Equals("repeat_until", StringComparison.OrdinalIgnoreCase)).ToList();

        if (meaningful.Count == 0 || !meaningful.Any(t => t.Succeeded))
            return new DistillationResult(safeApp, 0, Array.Empty<string>(), SkippedNoSignal: true);

        var redactor = new RedactionEngine();
        var redactOpts = new RedactionOptions
        {
            RedactPhones = true,
            RedactEmails = true,
            RedactUrls = true,
            RedactCards = true
        };

        string version = string.IsNullOrWhiteSpace(appVersion) ? "Desktop" : appVersion.Trim();
        string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var existingSections = store.GetSections(safeApp);
        var updatedWorkflows = new List<string>();

        // 1. Distill UI Map (UIA vs Canvas/Vision + Mouse Burst + Verified Shortcuts)
        bool usedVision = meaningful.Any(t => t.UsedVisionImage);
        bool usedMouseBurst = meaningful.Any(t => t.UsedMouseBurst);
        bool usedUiaOnlyLook = meaningful.Any(t => t.ToolName.Equals("look", StringComparison.OrdinalIgnoreCase) && !t.UsedVisionImage && t.Succeeded);

        var newShortcuts = meaningful
            .Where(t => t.Succeeded)
            .SelectMany(t => t.KeysOrShortcuts)
            .Select(k => k.Trim().ToLowerInvariant())
            .Where(k => k.Length >= 2 && k.Length <= 24 && !IgnoredPlainKeys.Contains(k) && !AppMemoryStore.ContainsSecret(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingUiMap = existingSections.FirstOrDefault(s =>
            s.Category == AppMemoryCategory.UiMap ||
            s.WorkflowName.Equals("UI Map", StringComparison.OrdinalIgnoreCase));

        var mergedShortcuts = new List<string>();
        if (existingUiMap is not null)
        {
            var m = Regex.Match(existingUiMap.Body, @"Verified shortcuts:\s*(.+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                foreach (var sc in m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var cleanSc = sc.Trim('`', '.', ' ');
                    if (!string.IsNullOrWhiteSpace(cleanSc) && !mergedShortcuts.Contains(cleanSc, StringComparer.OrdinalIgnoreCase))
                        mergedShortcuts.Add(cleanSc);
                }
            }
        }
        foreach (var sc in newShortcuts)
        {
            if (!mergedShortcuts.Contains(sc, StringComparer.OrdinalIgnoreCase))
                mergedShortcuts.Add(sc);
        }
        if (mergedShortcuts.Count > MaxShortcutsInUiMap)
            mergedShortcuts = mergedShortcuts.Take(MaxShortcutsInUiMap).ToList();

        var uiMapSb = new StringBuilder();
        if (usedVision && !usedUiaOnlyLook)
            uiMapSb.AppendLine("- Surface: Canvas/Vision-assisted — escalate to `look(show=\"both\")` + stamped 100px coordinate grid when UIA lacks targets.");
        else if (usedVision)
            uiMapSb.AppendLine("- Surface: Hybrid UIA + Vision — inspect chrome/dialogs via `look(show=\"elements\")` and canvas regions via `look(show=\"both\")`.");
        else
            uiMapSb.AppendLine("- Surface: UIA-friendly — prefer `look(show=\"elements\")` before escalating to vision.");

        if (usedMouseBurst)
            uiMapSb.AppendLine("- Fast Input: Supports `act(pace=\"burst\", foreground=true)` for rapid coordinate click/drag/scroll/wait/wait_change sequences.");

        if (mergedShortcuts.Count > 0)
            uiMapSb.AppendLine($"- Verified shortcuts: {string.Join(", ", mergedShortcuts.Select(s => $"`{s}`"))}");

        var uiMapBody = SanitizeSnippet(uiMapSb.ToString().Trim(), redactor, redactOpts);
        if (!string.IsNullOrWhiteSpace(uiMapBody) && !AppMemoryStore.ContainsSecret(uiMapBody))
        {
            store.SaveSection(safeApp, new AppMemorySection(
                "UI Map",
                MemoryProvenance.VerifiedPc,
                version,
                today,
                null,
                uiMapBody,
                AppMemoryCategory.UiMap));
            updatedWorkflows.Add("UI Map");
        }

        // 2. Distill Playbook when >= 2 verified action steps succeeded AND flow carries real signal (not just raw repeated click/drag noise)
        var rawSteps = meaningful
            .Where(t => t.Succeeded && t.ActionSteps.Count > 0)
            .SelectMany(t => t.ActionSteps)
            .Select(s => SanitizeSnippet(s, redactor, redactOpts))
            .Where(s => !string.IsNullOrWhiteSpace(s) && !AppMemoryStore.ContainsSecret(s))
            .ToList();

        var collapsedSteps = CollapseRepeatedSteps(rawSteps).Take(MaxStepsInPlaybook).ToList();
        bool hasMeaningfulPlaybookSignal =
            collapsedSteps.Count >= 2 ||
            collapsedSteps.Any(s =>
                s.StartsWith("key ", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("launch ", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("mouse_burst", StringComparison.OrdinalIgnoreCase) ||
                s.Contains('"', StringComparison.Ordinal));

        if (rawSteps.Count >= 2 && hasMeaningfulPlaybookSignal)
        {
            var title = BuildPlaybookTitle(userPrompt, redactor, redactOpts);
            var playbookBody = $"Verified flow: {string.Join(" -> ", collapsedSteps)}.";
            if (playbookBody.Length <= 500 && !AppMemoryStore.ContainsSecret(playbookBody))
            {
                store.SaveSection(safeApp, new AppMemorySection(
                    title,
                    MemoryProvenance.VerifiedPc,
                    version,
                    today,
                    null,
                    playbookBody,
                    AppMemoryCategory.Playbooks));
                updatedWorkflows.Add(title);
            }
        }

        // 3. Distill Gotchas when recoverable obstacles occurred alongside a successful turn
        var newGotchas = meaningful
            .Where(t => !string.IsNullOrWhiteSpace(t.ErrorOrGotcha))
            .Select(t => FormatGotchaBullet(t.ErrorOrGotcha!, redactor, redactOpts))
            .Where(g => !string.IsNullOrWhiteSpace(g) && !AppMemoryStore.ContainsSecret(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (newGotchas.Count > 0)
        {
            var existingGotchas = existingSections.FirstOrDefault(s =>
                s.Category == AppMemoryCategory.Gotchas ||
                s.WorkflowName.Equals("Gotchas", StringComparison.OrdinalIgnoreCase));

            var mergedGotchas = new List<string>();
            if (existingGotchas is not null)
            {
                foreach (var line in existingGotchas.Body.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var clean = line.TrimStart('-', '*', ' ').Trim();
                    if (!string.IsNullOrWhiteSpace(clean) && !mergedGotchas.Contains(clean, StringComparer.OrdinalIgnoreCase))
                        mergedGotchas.Add(clean);
                }
            }
            foreach (var g in newGotchas)
            {
                if (!mergedGotchas.Contains(g, StringComparer.OrdinalIgnoreCase))
                    mergedGotchas.Add(g);
            }
            if (mergedGotchas.Count > MaxGotchas)
                mergedGotchas = mergedGotchas.Skip(mergedGotchas.Count - MaxGotchas).ToList();

            var gotchaBody = string.Join("\n", mergedGotchas.Select(g => $"- {g}"));
            if (!string.IsNullOrWhiteSpace(gotchaBody) && !AppMemoryStore.ContainsSecret(gotchaBody))
            {
                store.SaveSection(safeApp, new AppMemorySection(
                    "Gotchas",
                    MemoryProvenance.VerifiedPc,
                    version,
                    today,
                    null,
                    gotchaBody,
                    AppMemoryCategory.Gotchas));
                updatedWorkflows.Add("Gotchas");
            }
        }

        return new DistillationResult(safeApp, updatedWorkflows.Count, updatedWorkflows);
    }

    private static string BuildPlaybookTitle(string? userPrompt, RedactionEngine redactor, RedactionOptions opts)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
            return "Playbook: Verified Flow";

        var clean = SanitizeSnippet(userPrompt, redactor, opts);
        // Strip injected wrapper tags if present
        var reqIdx = clean.LastIndexOf("[User Request]", StringComparison.OrdinalIgnoreCase);
        if (reqIdx >= 0)
            clean = clean[(reqIdx + "[User Request]".Length)..].Trim();

        clean = Regex.Replace(clean, @"[\r\n\t\[\]|]+", " ");
        clean = Regex.Replace(clean, @"\s+", " ").Trim();

        if (clean.Length < 4 || AppMemoryStore.ContainsSecret(clean))
            return "Playbook: Verified Flow";

        if (clean.Length > 48)
            clean = clean[..48].TrimEnd() + "…";

        return $"Playbook: {clean}";
    }

    private static List<string> CollapseRepeatedSteps(IReadOnlyList<string> steps)
    {
        var result = new List<string>();
        int i = 0;
        while (i < steps.Count)
        {
            var cur = steps[i];
            int count = 1;
            while (i + count < steps.Count && string.Equals(steps[i + count], cur, StringComparison.OrdinalIgnoreCase))
                count++;
            result.Add(count > 1 ? $"{cur} ×{count}" : cur);
            i += count;
        }
        return result;
    }

    private static string FormatGotchaBullet(string rawError, RedactionEngine redactor, RedactionOptions opts)
    {
        var lower = rawError.ToLowerInvariant();

        // Filter out transient stale-observation and LLM schema/syntax errors — never pollute long-term app Gotchas
        if (lower.Contains("unsupported native action") ||
            lower.Contains("empty key sequence") ||
            lower.Contains("interface structure changed in the observed target") ||
            lower == "tool_error")
            return string.Empty;

        if (lower.Contains("handoff") || lower.Contains("without the mouse") || lower.Contains("bringing the browser in front"))
            return "Requires `foreground=true` for direct mouse/keyboard interaction on this surface.";
        if (lower.Contains("focus_lost"))
            return "Mouse/key burst stopped due to focus change — re-verify foreground window before retrying.";
        if (lower.Contains("user_mouse_moved"))
            return "Mouse burst yielded to user mouse movement — confirm before resuming.";
        if (lower.Contains("wait_change_timeout"))
            return "Local `wait_change` pixel trigger timed out — re-verify target pixel coordinates or color condition.";
        if (lower.Contains("occluded"))
            return "Controls can be occluded after scrolling — scroll cleanly into view and re-run `look` before clicking.";
        if (lower.Contains("stall"))
            return "Key burst stalled with no visual change — check canvas focus or switch tactic.";

        var sanitized = SanitizeSnippet(rawError, redactor, opts);
        sanitized = Regex.Replace(sanitized, @"[\r\n]+", " ").Trim();
        if (sanitized.Length > 140) sanitized = sanitized[..140].TrimEnd() + "…";
        return sanitized;
    }

    private static string SanitizeSnippet(string input, RedactionEngine redactor, RedactionOptions opts)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var redacted = redactor.Redact(input, opts);
        return AppMemoryStore.ContainsSecret(redacted) ? string.Empty : redacted.Trim();
    }
}
