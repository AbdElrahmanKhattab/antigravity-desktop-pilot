using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Filters obvious Whisper background-noise hallucinations (e.g., garbled mixed-script
/// output spanning 3+ unrelated writing systems like Arabic + CJK + Hangul + Latin in one short utterance)
/// while preserving valid bilingual Arabic + English desktop commands.
/// </summary>
public static class VoiceTranscriptGuard
{
    public static bool IsLikelyHallucination(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        if (trimmed.Length < 2) return true;

        bool hasArabic = false;
        bool hasLatin = false;
        bool hasCjk = false;
        bool hasHangul = false;
        bool hasCyrillic = false;

        foreach (char ch in trimmed)
        {
            if (ch is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\u08A0' and <= '\u08FF')
                hasArabic = true;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
                hasLatin = true;
            else if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3040' and <= '\u30FF')
                hasCjk = true;
            else if (ch is >= '\uAC00' and <= '\uD7AF' or >= '\u1100' and <= '\u11FF')
                hasHangul = true;
            else if (ch is >= '\u0400' and <= '\u04FF')
                hasCyrillic = true;
        }

        int scriptCount = (hasArabic ? 1 : 0) + (hasLatin ? 1 : 0) + (hasCjk ? 1 : 0) + (hasHangul ? 1 : 0) + (hasCyrillic ? 1 : 0);
        // Bilingual Arabic + English (2 scripts) is normal; 3+ scripts (e.g. Arabic + CJK/Hangul + Latin) is Whisper noise hallucination.
        if (scriptCount >= 3) return true;

        // CJK or Hangul mixed with Arabic is never a valid Egyptian Arabic / English desktop command.
        if (hasArabic && (hasCjk || hasHangul || hasCyrillic)) return true;

        // Pure punctuation / repeated filler
        if (Regex.IsMatch(trimmed, @"^[\p{P}\s]+$")) return true;

        return false;
    }
}
