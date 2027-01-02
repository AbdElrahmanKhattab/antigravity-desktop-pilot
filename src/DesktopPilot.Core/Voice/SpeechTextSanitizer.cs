using System.Text;
using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Cleans LLM output (Markdown, fenced code, URLs, JSON payloads, hwnd IDs, file paths)
/// into crisp, natural spoken text and streams complete sentences incrementally from token chunks.
/// </summary>
public static class SpeechTextSanitizer
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(150);

    private static readonly Regex FencedCodeRegex = new(@"```[\s\S]*?```", RegexOptions.Compiled, RxTimeout);
    private static readonly Regex InlineCodeRegex = new(@"`([^`]*)`", RegexOptions.Compiled, RxTimeout);
    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\((?:https?://|file://|mailto:)[^)]+\)", RegexOptions.Compiled | RegexOptions.IgnoreCase, RxTimeout);
    private static readonly Regex RawUrlRegex = new(@"https?://\S+|www\.\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase, RxTimeout);
    private static readonly Regex WindowsPathRegex = new(@"\b[A-Za-z]:\\[^\s""'`<>|]+", RegexOptions.Compiled, RxTimeout);
    private static readonly Regex HwndTokenRegex = new(@"\bhwnd\s*=\s*\d+\b", RegexOptions.Compiled | RegexOptions.IgnoreCase, RxTimeout);
    private static readonly Regex JsonBlockRegex = new(@"\{[^{}]{12,}\}|\[[^\[\]]{16,}\]", RegexOptions.Compiled, RxTimeout);
    private static readonly Regex MarkdownNoiseRegex = new(@"(?m)^\s{0,3}(?:#{1,6}\s+|[-*•]\s+|>\s+)|\*\*|__|~~", RegexOptions.Compiled, RxTimeout);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled, RxTimeout);

    public static string SanitizeForSpeech(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var s = raw;
        s = FencedCodeRegex.Replace(s, " ");
        s = MarkdownLinkRegex.Replace(s, "$1");
        s = RawUrlRegex.Replace(s, " ");
        s = WindowsPathRegex.Replace(s, " ");
        s = HwndTokenRegex.Replace(s, " ");
        s = JsonBlockRegex.Replace(s, " ");
        s = InlineCodeRegex.Replace(s, "$1");
        s = MarkdownNoiseRegex.Replace(s, " ");
        s = s.Replace("|", " ", StringComparison.Ordinal);
        s = MultiSpaceRegex.Replace(s, " ").Trim();

        // Drop purely symbolic/punctuation remnants
        if (s.Length == 0 || !s.Any(char.IsLetterOrDigit))
            return string.Empty;

        return s;
    }

    public static string DetectPrimaryLanguage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";
        int arabic = 0;
        int latin = 0;
        foreach (char ch in text)
        {
            if (ch is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\u08A0' and <= '\u08FF')
                arabic++;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
                latin++;
        }
        return arabic > 0 && arabic >= latin / 2 ? "ar" : "en";
    }
}

/// <summary>
/// Buffers streaming text deltas from AcpSessionClient.TextChunkReceived and yields complete
/// sanitized sentences immediately so TTS begins speaking on sentence 1 without waiting for end_turn.
/// </summary>
public sealed class SentenceStreamBuffer
{
    private readonly StringBuilder _buf = new();
    private bool _inCodeFence;

    public IReadOnlyList<string> Append(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return Array.Empty<string>();
        _buf.Append(chunk);
        return ExtractReadySentences(flushAll: false);
    }

    public IReadOnlyList<string> Flush() => ExtractReadySentences(flushAll: true);

    public void Reset()
    {
        _buf.Clear();
        _inCodeFence = false;
    }

    private IReadOnlyList<string> ExtractReadySentences(bool flushAll)
    {
        var results = new List<string>();
        var current = _buf.ToString();
        int consumed = 0;

        for (int i = 0; i < current.Length; i++)
        {
            // Track fenced code blocks so we don't speak code lines
            if (i + 2 < current.Length && current[i] == '`' && current[i + 1] == '`' && current[i + 2] == '`')
            {
                _inCodeFence = !_inCodeFence;
                i += 2;
                continue;
            }
            if (_inCodeFence) continue;

            char c = current[i];
            bool isLineBreak = c == '\n';
            bool isSentenceEnd = c is '!' or '?' or '؟' or '؛';
            if (c == '.')
            {
                bool prevDigit = i > 0 && char.IsDigit(current[i - 1]);
                bool nextDigit = i + 1 < current.Length && char.IsDigit(current[i + 1]);
                bool nextWordNoSpace = i + 1 < current.Length && char.IsLetterOrDigit(current[i + 1]); // e.g. chess.com
                bool endOrSpace = i + 1 >= current.Length || char.IsWhiteSpace(current[i + 1]);
                if (!prevDigit && !nextDigit && !nextWordNoSpace && endOrSpace)
                    isSentenceEnd = true;
            }

            if (isSentenceEnd || (isLineBreak && (i - consumed) >= 24))
            {
                var segment = current[consumed..(i + 1)];
                consumed = i + 1;
                var clean = SpeechTextSanitizer.SanitizeForSpeech(segment);
                if (clean.Length >= 2)
                    results.Add(clean);
            }
        }

        if (consumed > 0)
            _buf.Remove(0, consumed);

        if (flushAll && _buf.Length > 0)
        {
            var tail = SpeechTextSanitizer.SanitizeForSpeech(_buf.ToString());
            _buf.Clear();
            _inCodeFence = false;
            if (tail.Length >= 2)
                results.Add(tail);
        }

        return results;
    }
}
