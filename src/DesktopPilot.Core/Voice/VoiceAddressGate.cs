using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Voice;

public enum VoiceDirectiveKind
{
    Ignore,
    NewPrompt,
    Stop,
    LiveSteering,
    DetourAndResume,
    CancelPendingResume
}

public sealed record VoiceGateDecision(
    VoiceDirectiveKind Kind,
    string CleanedText,
    bool MatchedWakeWord,
    string Reason);

/// <summary>
/// 0-token local C# Hybrid Wake/Address Gate for Hands-Free mode.
/// Distinguishes casual room conversation (silently ignored, never sent to the cloud) from
/// wake-word commands, 8s follow-up replies, explicit Stop commands, live mid-task steering
/// ("وقف الشرح والعب بس" / "اشرحلي الحركات في مربع"), and mid-task detours ("اعمل كذا الأول وبعدين ارجع").
/// </summary>
public static class VoiceAddressGate
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);

    public static readonly string[] DefaultWakeWords =
        ["بايلوت", "يا بايلوت", "بيلوت", "يا بيلوت", "pilot", "hey pilot", "antigravity"];

    private static readonly Regex StopOnlyRegex = new(
        @"^(?:وقف|قف|توقف|استوب|ستوب|استنى|خلاص\s+وقف|stop|cancel|abort|halt|shut\s+up|be\s+quiet|اسكت)\b[\s\.!؟?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RxTimeout);

    private static readonly Regex CancelResumeRegex = new(
        @"(?:لغّي\s+الرجوع|الغ[يی]\s+الرجوع|متكملش|ما\s+تكملش|ما\s+ترجعش|مش\s+لازم\s+ترجع|cancel\s+resume|don'?t\s+(?:go\s+back|resume)|skip\s+resume)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RxTimeout);

    private static readonly Regex DetourRegex = new(
        @"(?:الأول\s+وبعد(?:ين|\s+كده|\s+ما\s+تخلص)?\s+(?:ارجع|كمّل|كمل)|اعمل\s+.+\s+الأول|شوف\s+.+\s+الأول|رد\s+على\s+.+\s+الأول|قبل\s+ما\s+تكمل|first(?:,?\s+.+)?\s+(?:and\s+)?then\s+(?:come\s+back|return|resume|continue)|(?:check|open|reply|do)\s+.+\s+first\b|pause\s+.+\s+(?:and|then)\s+(?:check|open|reply|do))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RxTimeout);

    private static readonly Regex DirectMidTaskControlRegex = new(
        @"(?:وقف\s+الشرح|ما\s+تشرحش|متشرحش|بدون\s+شرح|من\s+غير\s+شرح|اشرحلي|اشرح\s+لي|اشرح\s+الحركات|في\s+مربع|العب\s+بس|كمل\s+بس|كمّل\s+بس|سرّع|اسرع|بطّأ|stop\s+explaining|don'?t\s+explain|no\s+explanation|explain\s+(?:your\s+)?(?:moves|steps|next)|in\s+a\s+box|just\s+play|go\s+faster|slow\s+down|skip\s+explanation|mute|quiet)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RxTimeout);

    public static IReadOnlyList<string> ParseWakeWords(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return DefaultWakeWords;
        var list = csv.Split([',', ';', '،', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => w.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list.Count > 0 ? list : DefaultWakeWords;
    }

    public static VoiceGateDecision Classify(
        string? rawTranscript,
        bool isTaskActive,
        bool inFollowUpWindow,
        bool hasPendingResume,
        string? wakeWordsCsv = null,
        bool strictWakeWordOnly = false)
    {
        if (string.IsNullOrWhiteSpace(rawTranscript))
            return new VoiceGateDecision(VoiceDirectiveKind.Ignore, "", false, "empty");

        var trimmed = rawTranscript.Trim();
        var wakeWords = ParseWakeWords(wakeWordsCsv);
        bool matchedWake = TryStripWakeWord(trimmed, wakeWords, out var stripped);
        var effective = matchedWake ? stripped : trimmed;

        // 1. Explicit cancel of a queued auto-resume
        if (hasPendingResume && (matchedWake || !strictWakeWordOnly) && CancelResumeRegex.IsMatch(effective))
            return new VoiceGateDecision(VoiceDirectiveKind.CancelPendingResume, effective, matchedWake, "cancel_resume");

        // 2. Explicit Stop / Abort command
        if ((isTaskActive || matchedWake) && StopOnlyRegex.IsMatch(effective))
            return new VoiceGateDecision(VoiceDirectiveKind.Stop, effective, matchedWake, "stop_command");

        if (isTaskActive)
        {
            // During an active task, require EITHER the wake word OR a high-confidence task-control/detour phrase
            if (DetourRegex.IsMatch(effective) && (matchedWake || !strictWakeWordOnly))
                return new VoiceGateDecision(VoiceDirectiveKind.DetourAndResume, effective, matchedWake, "detour_and_resume");

            if (matchedWake)
            {
                if (string.IsNullOrWhiteSpace(effective))
                    return new VoiceGateDecision(VoiceDirectiveKind.Ignore, "", true, "wake_word_only");
                if (StopOnlyRegex.IsMatch(effective))
                    return new VoiceGateDecision(VoiceDirectiveKind.Stop, effective, true, "wake_stop");
                return new VoiceGateDecision(VoiceDirectiveKind.LiveSteering, effective, true, "wake_live_steering");
            }

            if (!strictWakeWordOnly && DirectMidTaskControlRegex.IsMatch(effective))
                return new VoiceGateDecision(VoiceDirectiveKind.LiveSteering, effective, false, "direct_task_control");

            return new VoiceGateDecision(VoiceDirectiveKind.Ignore, "", false, "background_chatter_mid_task");
        }

        // Idle (no active task): accept wake word OR follow-up conversation window
        if (matchedWake)
        {
            if (string.IsNullOrWhiteSpace(effective))
                return new VoiceGateDecision(VoiceDirectiveKind.Ignore, "", true, "wake_word_only");
            return new VoiceGateDecision(VoiceDirectiveKind.NewPrompt, effective, true, "wake_new_prompt");
        }

        if (inFollowUpWindow)
            return new VoiceGateDecision(VoiceDirectiveKind.NewPrompt, trimmed, false, "follow_up_window");

        return new VoiceGateDecision(VoiceDirectiveKind.Ignore, "", false, "background_chatter_idle");
    }

    private static bool TryStripWakeWord(string text, IReadOnlyList<string> wakeWords, out string remainder)
    {
        remainder = text;
        // Sort longest-first so "يا بايلوت" matches before "بايلوت" and "hey pilot" before "pilot"
        foreach (var wake in wakeWords.OrderByDescending(w => w.Length))
        {
            int idx = text.IndexOf(wake, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;

            // Ensure wake word is near the start (within first 24 chars, e.g. "لو سمحت يا بايلوت ...") and on a word boundary
            if (idx > 24) continue;
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int after = idx + wake.Length;
            bool rightOk = after >= text.Length || !char.IsLetterOrDigit(text[after]);
            if (!leftOk || !rightOk) continue;

            var rest = text[after..].TrimStart(' ', ',', '،', ':', ';', '-', '.', '!', '?', '؟');
            remainder = rest.Trim();
            return true;
        }
        return false;
    }
}
