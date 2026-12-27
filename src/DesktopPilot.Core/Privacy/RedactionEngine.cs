using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Privacy;

public sealed class RedactionEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex PhonePattern = new(
        @"(?:\+?20[\s\-\.]?1[0125](?:[\s\-\.]?\d){8}|01[0125](?:[\s\-\.]?\d){8}|\+\d{1,3}[\s\-\.]?(?:\(?\d{2,4}\)?[\s\-\.]?){2,4}\d{2,4})",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex EmailPattern = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex UrlPattern = new(
        @"(?:https?://[^\s""'<>]+|www\.[^\s""'<>]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);

    private static readonly Regex CardPattern = new(
        @"\b(?:\d[\s\-]?){13,19}\b",
        RegexOptions.Compiled, RegexTimeout);

    private static readonly string[] DeniedSubtreeKeywords =
    [
        "sidebar", "chat list", "chats", "conversations", "tab strip", "tablist",
        "notification", "toast", "status bar", "bookmarks", "extensions"
    ];

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _valueToPlaceholder = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _counters = new(StringComparer.OrdinalIgnoreCase);

    public string Redact(string? input, RedactionOptions? options = null)
    {
        if (string.IsNullOrEmpty(input)) return input ?? "";
        options ??= new RedactionOptions();

        var allowSet = options.AllowTerms
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(NormalizeForDetection)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var normalized = NormalizeForDetection(input);
        var result = normalized;

        if (options.RedactEmails)
            result = ReplaceMatches(result, EmailPattern, "EMAIL", allowSet);

        if (options.RedactUrls)
            result = ReplaceMatches(result, UrlPattern, "URL", allowSet);

        if (options.RedactPhones)
            result = ReplaceMatches(result, PhonePattern, "PHONE", allowSet);

        if (options.RedactCards)
            result = ReplaceMatches(result, CardPattern, "CARD", allowSet);

        foreach (var rawTerm in options.CustomTerms)
        {
            if (string.IsNullOrWhiteSpace(rawTerm)) continue;
            var term = NormalizeForDetection(rawTerm.Trim());
            if (allowSet.Contains(term)) continue;
            try
            {
                var rx = new Regex(Regex.Escape(term), RegexOptions.IgnoreCase, RegexTimeout);
                result = ReplaceMatches(result, rx, "TERM", allowSet);
            }
            catch { }
        }

        return result;
    }

    public static string NormalizeForDetection(string text)
    {
        var nfkc = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(nfkc.Length);
        foreach (char c in nfkc)
        {
            if (c is (>= '\u200B' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or '\uFEFF')
                continue;

            if (c is >= '\u0660' and <= '\u0669')
                sb.Append((char)('0' + (c - '\u0660')));
            else if (c is >= '\u06F0' and <= '\u06F9')
                sb.Append((char)('0' + (c - '\u06F0')));
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool IsDeniedRoleOrName(string? role, string? name)
    {
        var r = (role ?? "").Trim().ToLowerInvariant();
        if (r is "tab" or "tablist" or "tabitem") return true;

        var combined = $"{r} {(name ?? "").ToLowerInvariant()}";
        foreach (var kw in DeniedSubtreeKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string ComputeAnchorHash(string text)
    {
        var norm = NormalizeForDetection(text).Trim();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return Convert.ToHexStringLower(bytes);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _valueToPlaceholder.Clear();
            _counters.Clear();
        }
    }

    private string ReplaceMatches(string input, Regex pattern, string category, HashSet<string> allowSet)
    {
        try
        {
            return pattern.Replace(input, m =>
            {
                var val = m.Value.Trim();
                if (string.IsNullOrEmpty(val) || allowSet.Contains(val))
                    return m.Value;
                return GetOrCreatePlaceholder(category, val);
            });
        }
        catch (RegexMatchTimeoutException)
        {
            return input;
        }
    }

    private string GetOrCreatePlaceholder(string category, string canonicalValue)
    {
        lock (_lock)
        {
            var key = $"{category}:{canonicalValue}";
            if (_valueToPlaceholder.TryGetValue(key, out var existing))
                return existing;

            int next = _counters.TryGetValue(category, out var cur) ? cur + 1 : 1;
            _counters[category] = next;
            var placeholder = $"[{category}_{next}]";
            _valueToPlaceholder[key] = placeholder;
            return placeholder;
        }
    }
}
