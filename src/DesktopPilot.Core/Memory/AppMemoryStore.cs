using System.Text;
using System.Text.RegularExpressions;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.Core.Memory;

public enum MemoryProvenance
{
    VerifiedPc,
    Researched,
    Inferred,
    Stale
}

public enum AppMemoryCategory
{
    UiMap,
    Playbooks,
    Gotchas
}

public sealed record AppMemorySection(
    string WorkflowName,
    MemoryProvenance Provenance,
    string AppVersion,
    string LastVerifiedDate,
    string? SourceUrl,
    string Body,
    AppMemoryCategory Category = AppMemoryCategory.Playbooks);

public sealed class AppMemoryStore
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex SecretPattern = new(
        @"(AIza[0-9A-Za-z\-_]{20,}|sk-[0-9A-Za-z]{20,}|Bearer\s+[0-9A-Za-z\-_.]{16,}|password\s*[:=]\s*\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex DatePattern = new(
        @"^\d{4}-\d{2}-\d{2}$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly (string Keyword, string AppKey)[] MultilingualAliases =
    [
        ("microsoft store", "msstore"),
        ("google.com", "chrome"),
        ("كاب كات", "capcut"),
        ("في اس كود", "code"),
        ("vs code", "code"),
        ("vscode", "code"),
        ("fl studio", "fl64"),
        ("إف إل", "fl64"),
        ("chrome", "chrome"),
        ("كروم", "chrome"),
        ("brave", "brave"),
        ("بريف", "brave"),
        ("edge", "edge"),
        ("msedge", "edge"),
        ("ايدج", "edge"),
        ("notepad", "notepad"),
        ("نوتباد", "notepad"),
        ("مفكرة", "notepad"),
        ("store", "msstore"),
        ("ستور", "msstore"),
        ("المتجر", "msstore"),
        ("settings", "settings"),
        ("اعدادات", "settings"),
        ("إعدادات", "settings"),
        ("capcut", "capcut"),
        ("blender", "blender"),
        ("بلندر", "blender"),
        ("figma", "figma"),
        ("فيجما", "figma"),
        ("photoshop", "photoshop"),
        ("فوتوشوب", "photoshop"),
        ("mspaint", "mspaint"),
        ("paint", "mspaint"),
        ("الرسام", "mspaint"),
        ("باينت", "mspaint"),
        ("obs", "obs64")
    ];

    private static readonly HashSet<string> IgnoredActiveProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktoppilot", "desktoppilotapp", "desktoppilotbridge",
        "explorer", "shellexperiencehost", "startmenuexperiencehost",
        "searchhost", "searchapp", "textinputhost", "applicationframehost",
        "lockapp", "dwm", "csrss", "winlogon", "taskhostw"
    };

    private readonly string _rootDir;

    public string RootDirectory => _rootDir;

    public AppMemoryStore(string? rootDir = null)
    {
        _rootDir = rootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "app-memory");
        Directory.CreateDirectory(_rootDir);
    }

    public static bool ContainsSecret(string? text) =>
        !string.IsNullOrWhiteSpace(text) && SecretPattern.IsMatch(text);

    private static readonly string[] KnownExecutableExtensions =
    [
        ".exe", ".com", ".bat", ".cmd", ".lnk", ".msc"
    ];

    public static string? NormalizeAppKey(string? rawProcessOrApp)
    {
        if (string.IsNullOrWhiteSpace(rawProcessOrApp)) return null;
        var trimmed = rawProcessOrApp.Trim();
        if (trimmed.StartsWith("process:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["process:".Length..].Trim();

        // Take basename if a path was supplied
        if (trimmed.Contains('\\') || trimmed.Contains('/'))
            trimmed = Path.GetFileName(trimmed);

        // Only strip real executable extensions — NEVER strip dot-separated UWP/MSIX names like "Microsoft.Paint"!
        foreach (var ext in KnownExecutableExtensions)
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^ext.Length];
                break;
            }
        }

        // Strip MSIX version/publisher suffix if present (e.g. "Microsoft.Paint_11.2609.441.0_x64__8wekyb3d8bbwe")
        var underscoreIdx = trimmed.IndexOf('_');
        if (underscoreIdx > 0 && trimmed.Contains('.'))
            trimmed = trimmed[..underscoreIdx];

        var lowerDot = trimmed.ToLowerInvariant();
        if (lowerDot is "microsoft.paint" or "mspaint") return "mspaint";
        if (lowerDot is "microsoft.windowsnotepad" or "notepad") return "notepad";
        if (lowerDot is "microsoft.windowscalculator" or "calculatorapp" or "calc") return "calc";
        if (lowerDot is "microsoft.screensketch" or "snippingtool") return "snippingtool";
        if (lowerDot is "microsoft.windowsstore" or "winstore.app" or "winstore" or "winstoreapp") return "msstore";
        if (lowerDot is "msedge" or "microsoft.microsoftedge") return "edge";
        if (lowerDot is "systemsettings" or "windows.immersivecontrolpanel") return "settings";

        // For any other "Microsoft.<AppName>" UWP package ID, use the app segment rather than "microsoft"
        if (lowerDot.StartsWith("microsoft.", StringComparison.Ordinal) && lowerDot.Length > "microsoft.".Length)
            trimmed = trimmed["microsoft.".Length..];

        var safe = SanitizeName(trimmed).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(safe)) return null;

        return safe switch
        {
            "msedge" => "edge",
            "winstore" or "winstoreapp" => "msstore",
            "systemsettings" => "settings",
            _ => safe
        };
    }

    /// <summary>
    /// Dynamic dual detection:
    /// 1) Dynamically matches prompt against all folders in app-memory/ plus multilingual aliases.
    /// 2) Falls back to the active external foreground window process name (e.g. blender, fl64, brave)
    ///    when the user didn't explicitly name another app.
    /// </summary>
    public string? DetectAppHint(string prompt, string? activeProcessName = null)
    {
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var p = prompt.ToLowerInvariant();

            // 1a. Dynamic scan of actual folders in _rootDir (longest names first)
            foreach (var appFolder in ListApps().OrderByDescending(a => a.Length))
            {
                if (appFolder.Length < 2) continue;
                bool matched = appFolder.Length <= 4
                    ? Regex.IsMatch(p, $@"(?<![a-z0-9_]){Regex.Escape(appFolder)}(?![a-z0-9_])", RegexOptions.IgnoreCase, RegexTimeout)
                    : p.Contains(appFolder, StringComparison.Ordinal);
                if (matched)
                    return appFolder;
            }

            // 1b. Multilingual Arabic/English aliases
            foreach (var (keyword, appKey) in MultilingualAliases)
            {
                bool matched = keyword.Length <= 4 && keyword.All(char.IsAsciiLetterOrDigit)
                    ? Regex.IsMatch(p, $@"(?<![a-z0-9_]){Regex.Escape(keyword)}(?![a-z0-9_])", RegexOptions.IgnoreCase, RegexTimeout)
                    : p.Contains(keyword, StringComparison.Ordinal);
                if (matched)
                    return appKey;
            }
        }

        // 2. Active external foreground process fallback (never DesktopPilot itself, shell hosts, or sensitive apps)
        var activeKey = NormalizeAppKey(activeProcessName);
        if (!string.IsNullOrWhiteSpace(activeKey) &&
            !IgnoredActiveProcesses.Contains(activeKey) &&
            !SafetyPolicy.IsSensitiveWindow(activeProcessName, activeProcessName) &&
            !SafetyPolicy.IsSensitiveWindow(activeKey, activeKey))
        {
            return activeKey;
        }

        return null;
    }

    public void EnsureStarterMemories()
    {
        string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        SeedIfMissing("chrome", new AppMemorySection(
            "Navigate and Search",
            MemoryProvenance.Researched,
            "1.x",
            today,
            null,
            "To search or open a URL: either launch `chrome.exe` with the URL (`https://www.google.com/search?q=...`), OR focus the address bar (`ctrl+l`), type the query/URL, press `enter` (`{\"kind\":\"key\",\"key\":\"enter\"}`), wait 1s, and verify the page/tab title changed via `look` or `windows`."));

        SeedIfMissing("brave", new AppMemorySection(
            "Navigate and Search",
            MemoryProvenance.Researched,
            "1.x",
            today,
            null,
            "To search or open a URL: launch `brave.exe` with `https://www.google.com/search?q=...` or `ctrl+l` + `typeText` + `enter`, then verify the tab/page updated via `look` or `windows`. Never claim searched just because the window opened."));

        SeedIfMissing("msstore", new AppMemorySection(
            "Search Store Catalog",
            MemoryProvenance.VerifiedPc,
            "Win11",
            today,
            null,
            "After typing into the Microsoft Store search box, ALWAYS press `enter` (`{\"kind\":\"key\",\"key\":\"enter\"}`) or click the Search icon button, wait 1.5s, then call `look` to verify search results loaded before reporting completion."));

        SeedIfMissing("notepad", new AppMemorySection(
            "Type and Verify Text",
            MemoryProvenance.VerifiedPc,
            "Win11",
            today,
            null,
            "Find the `Document` / `Edit` element ID via `look`, type with `act`, then call `look` to read back the typed text and confirm it matches."));

        SeedIfMissing("settings", new AppMemorySection(
            "Open Settings Pages Directly",
            MemoryProvenance.Researched,
            "Win11",
            today,
            null,
            "Prefer `launch(app=\"ms-settings:...\")` (e.g. `ms-settings:display`, `ms-settings:sound`, `ms-settings:bluetooth`) to open the exact Settings page directly in the background, then inspect controls with `look(show=\"elements\")`."));

        SeedIfMissing("capcut", new AppMemorySection(
            "Canvas and Timeline Fallback",
            MemoryProvenance.Researched,
            "Desktop",
            today,
            null,
            "CapCut timeline/preview controls often lack UIA elements. Inspect with `look(show=\"elements\")` first; if targets are missing, escalate to `look(show=\"both\")` and act using `target:\"x,y\"` with the exact returned `screenshotId`."));
    }

    private void SeedIfMissing(string appName, AppMemorySection section)
    {
        var path = GetAppFilePath(appName);
        if (File.Exists(path)) return;
        SaveSection(appName, section);
    }

    public string GetAppFilePath(string appName)
    {
        var safe = SanitizeName(appName);
        var dir = Path.Combine(_rootDir, safe.ToLowerInvariant());
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{safe.ToUpperInvariant()}.md");
    }

    public void SaveSection(string appName, AppMemorySection section)
    {
        if (SecretPattern.IsMatch(section.Body) || SecretPattern.IsMatch(section.WorkflowName))
            throw new InvalidOperationException("Refused to store potential secret/token in AppMemoryStore.");

        var path = GetAppFilePath(appName);
        var existing = File.Exists(path) ? ParseSections(File.ReadAllText(path)) : new List<AppMemorySection>();
        existing.RemoveAll(s => s.WorkflowName.Equals(section.WorkflowName, StringComparison.OrdinalIgnoreCase));
        existing.Add(section);
        WriteSections(path, appName, existing);
    }

    public IReadOnlyList<string> ListApps()
    {
        if (!Directory.Exists(_rootDir)) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var dir in Directory.GetDirectories(_rootDir))
        {
            var name = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var md = Path.Combine(dir, $"{name.ToUpperInvariant()}.md");
            if (File.Exists(md)) list.Add(name.ToLowerInvariant());
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public IReadOnlyList<AppMemorySection> GetSections(string appName)
    {
        var safe = SanitizeName(appName);
        var md = Path.Combine(_rootDir, safe.ToLowerInvariant(), $"{safe.ToUpperInvariant()}.md");
        if (!File.Exists(md)) return Array.Empty<AppMemorySection>();
        return ParseSections(File.ReadAllText(md));
    }

    public bool DeleteSection(string appName, string workflowName)
    {
        var safe = SanitizeName(appName);
        var md = Path.Combine(_rootDir, safe.ToLowerInvariant(), $"{safe.ToUpperInvariant()}.md");
        if (!File.Exists(md)) return false;
        var existing = ParseSections(File.ReadAllText(md));
        int removed = existing.RemoveAll(s => s.WorkflowName.Equals(workflowName, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        WriteSections(md, appName, existing);
        return true;
    }

    public string RetrieveRelevantSections(string appName, string query, int maxChars = 1800, bool includeStale = false)
    {
        var path = GetAppFilePath(appName);
        if (!File.Exists(path)) return string.Empty;

        var sections = ParseSections(File.ReadAllText(path));
        if (!includeStale)
            sections = sections.Where(s => s.Provenance != MemoryProvenance.Stale).ToList();
        if (sections.Count == 0) return string.Empty;

        var terms = query.Split([' ', ',', '.', ':', ';', '/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .Select(t => t.ToLowerInvariant())
            .ToHashSet();

        bool mentionsObstacle = query.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                                query.Contains("fix", StringComparison.OrdinalIgnoreCase) ||
                                query.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
                                query.Contains("add-on", StringComparison.OrdinalIgnoreCase) ||
                                query.Contains("addon", StringComparison.OrdinalIgnoreCase) ||
                                query.Contains("مشكلة", StringComparison.Ordinal) ||
                                query.Contains("ناقص", StringComparison.Ordinal);

        var scored = sections
            .Select(s =>
            {
                var hay = $"{s.WorkflowName} {s.Body}".ToLowerInvariant();
                int termHits = terms.Count(t => hay.Contains(t, StringComparison.Ordinal));
                int score = termHits * 2;
                if (s.Provenance == MemoryProvenance.VerifiedPc) score += 2;
                if (s.Provenance == MemoryProvenance.Stale) score -= 2;
                if (s.Category == AppMemoryCategory.UiMap) score += 2;
                if (mentionsObstacle && s.Category == AppMemoryCategory.Gotchas) score += 3;
                return (Section: s, TermHits: termHits, Score: score);
            })
            .ToList();

        bool anyTermMatch = scored.Any(x => x.TermHits > 0);
        var selected = new List<AppMemorySection>();

        // Always prioritize at most 1 UI Map (gives UIA-vs-Canvas & verified shortcuts immediately)
        var uiMap = scored
            .Where(x => x.Section.Category == AppMemoryCategory.UiMap)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();
        if (uiMap.Section is not null)
            selected.Add(uiMap.Section);

        // Plus top 2 matching Playbooks / Gotchas (excluding zero-hit Inferred noise when a strong term match exists)
        var others = scored
            .Where(x => x.Section.Category != AppMemoryCategory.UiMap)
            .Where(x => !anyTermMatch || x.TermHits > 0 || x.Section.Provenance != MemoryProvenance.Inferred)
            .OrderByDescending(x => x.Score)
            .Take(2)
            .Select(x => x.Section);

        selected.AddRange(others);

        var sb = new StringBuilder();
        foreach (var sec in selected)
        {
            var block = FormatSectionForPresentation(sec);
            if (sb.Length + block.Length > maxChars) break;
            sb.AppendLine(block);
        }
        return sb.ToString().Trim();
    }

    private static readonly HashSet<string> ProvenanceTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "VERIFIED-PC", "RESEARCHED", "INFERRED", "STALE"
    };

    private static readonly HashSet<string> PlaceholderVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "unknown", "win11", "desktop", "1.x"
    };

    public int MarkStaleIfVersionChanged(string appName, string currentVersion)
    {
        var path = GetAppFilePath(appName);
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(currentVersion)) return 0;

        var normCurrent = NormalizeVersionForCompare(currentVersion);
        if (PlaceholderVersions.Contains(normCurrent)) return 0;

        var sections = ParseSections(File.ReadAllText(path));
        int changed = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            if (s.Provenance != MemoryProvenance.VerifiedPc) continue;
            var stored = (s.AppVersion ?? "").Trim();
            if (PlaceholderVersions.Contains(stored)) continue;

            if (!string.Equals(NormalizeVersionForCompare(stored), normCurrent, StringComparison.OrdinalIgnoreCase))
            {
                sections[i] = s with { Provenance = MemoryProvenance.Stale };
                changed++;
            }
        }
        if (changed > 0) WriteSections(path, appName, sections);
        return changed;
    }

    private static string NormalizeVersionForCompare(string version)
    {
        var trimmed = (version ?? "").Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
            return trimmed[1..];
        return trimmed;
    }

    private const string EncodedFormatMarker = "<!-- format: v2 -->";

    public static List<AppMemorySection> ParseSections(string markdown)
    {
        var result = new List<AppMemorySection>();
        var lines = markdown.Split(["\r\n", "\n"], StringSplitOptions.None);
        bool isEncodedV2 = lines.Any(l => string.Equals(l.Trim(), EncodedFormatMarker, StringComparison.OrdinalIgnoreCase));
        string? wf = null;
        var prov = MemoryProvenance.Inferred;
        var cat = AppMemoryCategory.Playbooks;
        bool explicitCat = false;
        string ver = "unknown";
        string date = "";
        string? src = null;
        var body = new StringBuilder();

        string Decode(string raw) => isEncodedV2 ? UnescapeMetadataField(raw) : raw;

        void Flush()
        {
            if (wf is not null)
            {
                var finalCat = explicitCat ? cat : InferCategoryFromWorkflowName(wf);
                result.Add(new AppMemorySection(wf, prov, ver, date, src, body.ToString().Trim(), finalCat));
                wf = null;
                explicitCat = false;
                body.Clear();
            }
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("## [Workflow:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                var end = line.IndexOf(']');
                wf = end > 13 ? line[13..end].Trim() : line[13..].Trim();
                prov = MemoryProvenance.Inferred;
                cat = AppMemoryCategory.Playbooks;
                explicitCat = false;
                ver = "unknown";
                date = "";
                src = null;
            }
            else if (wf is not null && line.StartsWith("Category:", StringComparison.OrdinalIgnoreCase))
            {
                cat = ParseCategoryLabel(line["Category:".Length..].Trim());
                explicitCat = true;
            }
            else if (wf is not null && line.StartsWith("Provenance:", StringComparison.OrdinalIgnoreCase))
            {
                var meta = line["Provenance:".Length..].Trim();
                if (meta.StartsWith('[')) meta = meta[1..];
                if (meta.EndsWith(']')) meta = meta[..^1];

                var parts = meta.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    prov = parts[0].ToUpperInvariant() switch
                    {
                        "STALE" => MemoryProvenance.Stale,
                        "VERIFIED-PC" => MemoryProvenance.VerifiedPc,
                        "RESEARCHED" => MemoryProvenance.Researched,
                        _ => MemoryProvenance.Inferred
                    };
                }

                if (parts.Length >= 3 && DatePattern.IsMatch(Decode(parts[2])))
                {
                    // Positional layout: [TAG | VERSION | DATE (| URL)]
                    var rawVer = Decode(parts[1]);
                    if (!string.IsNullOrWhiteSpace(rawVer) && !ProvenanceTags.Contains(rawVer))
                        ver = rawVer;
                    date = Decode(parts[2]);
                    if (parts.Length >= 4)
                    {
                        var rawUrl = Decode(parts[3]);
                        if (!string.IsNullOrWhiteSpace(rawUrl))
                            src = rawUrl;
                    }
                }
                else
                {
                    for (int idx = 1; idx < parts.Length; idx++)
                    {
                        var p = Decode(parts[idx]);
                        if (ProvenanceTags.Contains(p)) continue;

                        if (DatePattern.IsMatch(p))
                            date = p;
                        else if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            src = p;
                        else if (!string.IsNullOrWhiteSpace(p))
                            ver = p;
                    }
                }
            }
            else if (wf is not null)
            {
                body.AppendLine(line);
            }
        }
        Flush();
        return result;
    }

    private static void WriteSections(string path, string appName, List<AppMemorySection> sections)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# App Memory: {appName}");
        sb.AppendLine(EncodedFormatMarker);
        sb.AppendLine();
        foreach (var sec in sections)
        {
            sb.AppendLine(FormatSectionForStorage(sec));
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString());
    }

    private static string FormatSectionForStorage(AppMemorySection s)
    {
        var tag = FormatProvenanceTag(s.Provenance);
        var encVer = EscapeMetadataField(s.AppVersion);
        var encDate = EscapeMetadataField(s.LastVerifiedDate);
        var meta = string.IsNullOrWhiteSpace(s.SourceUrl)
            ? $"[{tag} | {encVer} | {encDate}]"
            : $"[{tag} | {encVer} | {encDate} | {EscapeMetadataField(s.SourceUrl)}]";
        var catLine = s.Category == AppMemoryCategory.Playbooks
            ? ""
            : $"Category: {FormatCategoryLabel(s.Category)}\n";
        return $"## [Workflow: {s.WorkflowName}]\n{catLine}Provenance: {meta}\n{s.Body}";
    }

    private static string FormatSectionForPresentation(AppMemorySection s)
    {
        var tag = FormatProvenanceTag(s.Provenance);
        var meta = string.IsNullOrWhiteSpace(s.SourceUrl)
            ? $"[{tag} | {s.AppVersion} | {s.LastVerifiedDate}]"
            : $"[{tag} | {s.AppVersion} | {s.LastVerifiedDate} | {s.SourceUrl}]";
        var catLine = s.Category == AppMemoryCategory.Playbooks
            ? ""
            : $"Category: {FormatCategoryLabel(s.Category)}\n";
        return $"## [Workflow: {s.WorkflowName}]\n{catLine}Provenance: {meta}\n{s.Body}";
    }

    private static string FormatCategoryLabel(AppMemoryCategory category) => category switch
    {
        AppMemoryCategory.UiMap => "UI Map",
        AppMemoryCategory.Gotchas => "Gotchas",
        _ => "Playbooks"
    };

    private static AppMemoryCategory ParseCategoryLabel(string raw) =>
        raw.Trim().ToLowerInvariant() switch
        {
            "ui map" or "uimap" or "ui_map" => AppMemoryCategory.UiMap,
            "gotchas" or "gotcha" => AppMemoryCategory.Gotchas,
            _ => AppMemoryCategory.Playbooks
        };

    private static AppMemoryCategory InferCategoryFromWorkflowName(string workflowName)
    {
        var lower = workflowName.Trim().ToLowerInvariant();
        if (lower.StartsWith("ui map", StringComparison.Ordinal) || lower.Contains("shortcuts", StringComparison.Ordinal))
            return AppMemoryCategory.UiMap;
        if (lower.StartsWith("gotcha", StringComparison.Ordinal))
            return AppMemoryCategory.Gotchas;
        return AppMemoryCategory.Playbooks;
    }

    private static string FormatProvenanceTag(MemoryProvenance provenance) => provenance switch
    {
        MemoryProvenance.VerifiedPc => "VERIFIED-PC",
        MemoryProvenance.Researched => "RESEARCHED",
        MemoryProvenance.Stale => "STALE",
        _ => "INFERRED"
    };

    private static string EscapeMetadataField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("%", "%25", StringComparison.Ordinal)
                    .Replace("|", "%7C", StringComparison.Ordinal);
    }

    private static string UnescapeMetadataField(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%', StringComparison.Ordinal))
            return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length)
            {
                var seq = value.AsSpan(i + 1, 2);
                if (seq.Equals("7C", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append('|');
                    i += 2;
                    continue;
                }
                if (seq.Equals("25", StringComparison.Ordinal))
                {
                    sb.Append('%');
                    i += 2;
                    continue;
                }
            }
            sb.Append(value[i]);
        }
        return sb.ToString();
    }

    private static string SanitizeName(string raw) =>
        new(raw.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
}
