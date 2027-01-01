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
/// Strictly disabled during Sensitive Sessions and validates every URI as http/https only.
/// </summary>
public static class BrowserFastPathParser
{
    private static readonly Regex BrowserNameRegex = new(
        @"\b(brave|chrome|edge|msedge|firefox)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DirectUrlRegex = new(
        @"(https?://[^\s""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BareDomainRegex = new(
        @"^(?:www\.)?[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?(?:\.[a-z]{2,12})(?:/[^\s]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EnglishSearchRegex = new(
        @"\bsearch(?:\s+google)?\s+(?:for\s+)?(?<q>[^,;\n]+?)(?=\s*(?:,|;|\.(?:\s|$)|(?:\band\s+(?:go|play|open|click|find|buy|watch|read|scroll|try|select|start)\b)|\bthen\b|\bin\s+(?:brave|chrome|edge|firefox)\b)|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ArabicSearchRegex = new(
        @"(?:وابحث|ابحث|دور|سيرش)\s+(?:عن\s+)?(?<q>[^,؛،\n]+?)(?=\s*(?:,|؛|،|\.(?:\s|$)|(?:والعبلي|والعب|وافتحلي|وافتح|وادخل|ودوس|وحاول|وهات|وهتلي|وجيب|ثم))|$)",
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

        // 2. Search query (English or Arabic), stopping cleanly at commas / conjunctions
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

        query = Regex.Replace(query.Trim().Trim('"', '\'', '.', '?', '!', ',', ';'), @"^(?:the|a|an)\s+", "", RegexOptions.IgnoreCase).Trim();
        if (query.Length < 2 || query.Length > 120) return false;

        // If the extracted target is itself a bare domain (e.g. "chess.com"), open it directly!
        if (BareDomainRegex.IsMatch(query))
        {
            var directUrl = $"https://{query}";
            if (!IsSafeHttpUrl(directUrl)) return false;
            intent = new BrowserFastPathIntent(browserApp, directUrl, null);
            return true;
        }

        var searchUrl = $"https://www.google.com/search?q={Uri.EscapeDataString(query)}";
        if (!IsSafeHttpUrl(searchUrl)) return false;

        intent = new BrowserFastPathIntent(browserApp, searchUrl, query);
        return true;
    }
}
