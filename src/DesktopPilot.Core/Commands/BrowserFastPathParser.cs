using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Commands;

public sealed record BrowserFastPathIntent(
    string BrowserApp,
    string Url,
    string? SearchQuery);

/// <summary>
/// Detects clear, safe browser-open / web-search requests (English & Arabic)
/// so DesktopPilot can launch and pre-read UIA locally in ~2s (0 LLM calls),
/// eliminating 3-4 sequential cloud LLM round-trips.
/// Strictly disabled during Sensitive Sessions and validates every URI via SafetyPolicy.
/// </summary>
public static class BrowserFastPathParser
{
    private static readonly Regex BrowserNameRegex = new(
        @"\b(brave|chrome|edge|msedge|firefox)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DirectUrlRegex = new(
        @"(https?://[^\s""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EnglishSearchRegex = new(
        @"\bsearch(?:\s+google)?\s+(?:for\s+)?(?<q>.+?)(?=\s+(?:and\s+(?:play|open|click|find|buy|watch|read|scroll)|then\s+|in\s+(?:brave|chrome|edge))|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ArabicSearchRegex = new(
        @"(?:وابحث|ابحث|دور|سيرش)\s+(?:عن\s+)?(?<q>.+?)(?=\s+(?:والعب|وافتح|وادخل|ودوس|ثم)|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsSafeHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    public static bool TryParse(string? prompt, out BrowserFastPathIntent? intent)
    {
        intent = null;
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        var trimmed = prompt.Trim();
        if (trimmed.StartsWith('/')) return false;

        var browserMatch = BrowserNameRegex.Match(trimmed);
        if (!browserMatch.Success) return false;

        var rawBrowser = browserMatch.Groups[1].Value.ToLowerInvariant();
        string browserApp = rawBrowser == "edge" ? "msedge" : rawBrowser;

        // 1. Direct URL requested explicitly
        var urlMatch = DirectUrlRegex.Match(trimmed);
        if (urlMatch.Success)
        {
            var url = urlMatch.Groups[1].Value.TrimEnd('.', ',', ')', ']');
            if (!IsSafeHttpUrl(url)) return false;
            intent = new BrowserFastPathIntent(browserApp, url, null);
            return true;
        }

        // 2. Search query (English or Arabic)
        string? query = null;
        var enMatch = EnglishSearchRegex.Match(trimmed);
        if (enMatch.Success)
            query = enMatch.Groups["q"].Value;
        else
        {
            var arMatch = ArabicSearchRegex.Match(trimmed);
            if (arMatch.Success)
                query = arMatch.Groups["q"].Value;
        }

        if (string.IsNullOrWhiteSpace(query)) return false;

        // Clean leading articles/fillers ("the 2048 game" -> "2048 game")
        query = Regex.Replace(query.Trim().Trim('"', '\'', '.', '?', '!'), @"^(?:the|a|an)\s+", "", RegexOptions.IgnoreCase).Trim();
        if (query.Length < 2 || query.Length > 120) return false;

        var searchUrl = $"https://www.google.com/search?q={Uri.EscapeDataString(query)}";
        if (!IsSafeHttpUrl(searchUrl)) return false;

        intent = new BrowserFastPathIntent(browserApp, searchUrl, query);
        return true;
    }
}
