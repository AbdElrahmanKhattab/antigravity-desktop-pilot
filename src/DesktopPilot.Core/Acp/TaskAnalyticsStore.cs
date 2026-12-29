using System.Text.Json;

namespace DesktopPilot.Core.Acp;

public sealed record TaskAnalyticsEntry(
    DateTime TimestampUtc,
    string ModelId,
    string PromptPreview,
    long DurationMs,
    int ToolCalls,
    long InputTokens,
    long CachedReadTokens,
    long OutputTokens,
    long ThoughtTokens,
    long TotalTokens,
    double? Delta5hPercent,
    double? DeltaWeeklyPercent,
    double? Remaining5hPercent,
    double? RemainingWeeklyPercent,
    string StopReason,
    long? FirstTokenMs = null,
    long? AcpStartMs = null,
    bool ColdStart = false,
    long? TotalToolMs = null,
    long? AvgLlmGapMs = null,
    long? FetchUsageMs = null);

public sealed record ModelAnalyticsSummary(
    string ModelId,
    int TaskCount,
    double AvgDurationSec,
    double AvgTotalTokens,
    double AvgDelta5hPercent,
    double AvgDeltaWeeklyPercent,
    double TotalDelta5hPercent,
    double TotalDeltaWeeklyPercent);

public sealed class TaskAnalyticsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private readonly string _filePath;
    private readonly object _lock = new();

    public TaskAnalyticsStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "analytics.jsonl");
    }

    public string FilePath => _filePath;

    public void Append(TaskAnalyticsEntry entry)
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(_filePath, JsonSerializer.Serialize(entry, JsonOpts) + Environment.NewLine);
        }
    }

    public IReadOnlyList<TaskAnalyticsEntry> LoadAll()
    {
        lock (_lock)
        {
            if (!File.Exists(_filePath)) return Array.Empty<TaskAnalyticsEntry>();
            var list = new List<TaskAnalyticsEntry>();
            foreach (var line in File.ReadLines(_filePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<TaskAnalyticsEntry>(line, JsonOpts);
                    if (item is not null) list.Add(item);
                }
                catch { }
            }
            return list;
        }
    }

    public IReadOnlyList<ModelAnalyticsSummary> GetModelSummaries()
    {
        var entries = LoadAll();
        if (entries.Count == 0) return Array.Empty<ModelAnalyticsSummary>();

        return entries
            .GroupBy(e => string.IsNullOrWhiteSpace(e.ModelId) ? "unknown" : e.ModelId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var items = g.ToList();
                var d5h = items.Where(x => x.Delta5hPercent.HasValue).Select(x => x.Delta5hPercent!.Value).ToList();
                var dWk = items.Where(x => x.DeltaWeeklyPercent.HasValue).Select(x => x.DeltaWeeklyPercent!.Value).ToList();
                return new ModelAnalyticsSummary(
                    g.Key,
                    items.Count,
                    items.Average(x => x.DurationMs / 1000.0),
                    items.Average(x => (double)x.TotalTokens),
                    d5h.Count > 0 ? d5h.Average() : 0.0,
                    dWk.Count > 0 ? dWk.Average() : 0.0,
                    d5h.Sum(),
                    dWk.Sum());
            })
            .OrderByDescending(s => s.TaskCount)
            .ThenBy(s => s.AvgDurationSec)
            .ToList();
    }

    public static (double? Delta5h, double? DeltaWeekly, double? Rem5h, double? RemWeekly) ComputeQuotaDelta(
        AccountUsageSnapshot? before,
        AccountUsageSnapshot? after)
    {
        var (b5h, bWk) = ExtractGeminiRemainingPct(before);
        var (a5h, aWk) = ExtractGeminiRemainingPct(after);

        double? d5h = (b5h.HasValue && a5h.HasValue) ? Math.Max(0, Math.Round(b5h.Value - a5h.Value, 2)) : null;
        double? dWk = (bWk.HasValue && aWk.HasValue) ? Math.Max(0, Math.Round(bWk.Value - aWk.Value, 2)) : null;
        return (d5h, dWk, a5h, aWk);
    }

    private static (double? Rem5h, double? RemWeekly) ExtractGeminiRemainingPct(AccountUsageSnapshot? snap)
    {
        if (snap is null || !string.IsNullOrWhiteSpace(snap.Error)) return (null, null);
        var gemini = snap.Groups.FirstOrDefault(g => g.Name.Contains("Gemini", StringComparison.OrdinalIgnoreCase));
        if (gemini is null) return (null, null);

        var b5h = gemini.Buckets.FirstOrDefault(b => b.Window == "5h" || b.Id.Contains("5h", StringComparison.OrdinalIgnoreCase));
        var bWk = gemini.Buckets.FirstOrDefault(b => b.Window == "weekly" || b.Id.Contains("weekly", StringComparison.OrdinalIgnoreCase));
        return (
            b5h is not null ? Math.Round(b5h.RemainingFraction * 100.0, 2) : null,
            bWk is not null ? Math.Round(bWk.RemainingFraction * 100.0, 2) : null);
    }
}
