using System.Text.Json;

namespace DesktopPilot.Core.Acp;

public sealed class SessionQuotaTracker
{
    private sealed record DailyQuotaRecord(string DateUtc, int DailyTurns, long DailyTotalTokens);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly object _lock = new();
    private string _todayUtc = DateTime.UtcNow.ToString("yyyy-MM-dd");

    public int SessionTurns { get; private set; }
    public long SessionInputTokens { get; private set; }
    public long SessionCachedReadTokens { get; private set; }
    public long SessionOutputTokens { get; private set; }
    public long SessionThoughtTokens { get; private set; }
    public long SessionTotalTokens { get; private set; }
    public long LastTurnInputTokens { get; private set; }
    public long LastTurnCachedReadTokens { get; private set; }
    public long LastTurnOutputTokens { get; private set; }

    public int DailyTurns { get; private set; }
    public long DailyTotalTokens { get; private set; }

    public SessionQuotaTracker(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "quota-usage.json");
        LoadDaily();
    }

    public void RecordTurn(AcpUsage usage)
    {
        lock (_lock)
        {
            RollDayIfNeeded();
            SessionTurns++;
            SessionInputTokens += usage.InputTokens;
            SessionCachedReadTokens += usage.CachedReadTokens;
            SessionOutputTokens += usage.OutputTokens;
            SessionThoughtTokens += usage.ThoughtTokens;
            SessionTotalTokens += usage.TotalTokens;

            LastTurnInputTokens = usage.InputTokens;
            LastTurnCachedReadTokens = usage.CachedReadTokens;
            LastTurnOutputTokens = usage.OutputTokens;

            DailyTurns++;
            DailyTotalTokens += usage.TotalTokens;
            SaveDaily();
        }
    }

    public void ResetSession()
    {
        lock (_lock)
        {
            SessionTurns = 0;
            SessionInputTokens = 0;
            SessionCachedReadTokens = 0;
            SessionOutputTokens = 0;
            SessionThoughtTokens = 0;
            SessionTotalTokens = 0;
            LastTurnInputTokens = 0;
            LastTurnCachedReadTokens = 0;
            LastTurnOutputTokens = 0;
        }
    }

    public string GetContextHealth(long warningThreshold = 120_000)
    {
        if (warningThreshold <= 0) warningThreshold = 120_000;
        lock (_lock)
        {
            if (SessionTotalTokens >= warningThreshold) return "Reset Recommended";
            if (SessionTotalTokens >= (long)(warningThreshold * 0.65)) return "Growing";
            return "Healthy";
        }
    }

    public string FormatCompactSummary(string activeModel)
    {
        lock (_lock)
        {
            return $"{activeModel} | Turn: {FmtK(LastTurnInputTokens)} (Cached {FmtK(LastTurnCachedReadTokens)}) | Session: {FmtK(SessionTotalTokens)} ({SessionTurns}t) | Today: {FmtK(DailyTotalTokens)}";
        }
    }

    private static string FmtK(long tokens) =>
        tokens >= 1000 ? $"{tokens / 1000.0:0.0}k" : tokens.ToString();

    private void RollDayIfNeeded()
    {
        var nowDate = DateTime.UtcNow.ToString("yyyy-MM-dd");
        if (!string.Equals(_todayUtc, nowDate, StringComparison.Ordinal))
        {
            _todayUtc = nowDate;
            DailyTurns = 0;
            DailyTotalTokens = 0;
        }
    }

    private void LoadDaily()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var rec = JsonSerializer.Deserialize<DailyQuotaRecord>(File.ReadAllText(_filePath), JsonOpts);
            if (rec is null) return;
            if (string.Equals(rec.DateUtc, _todayUtc, StringComparison.Ordinal))
            {
                DailyTurns = rec.DailyTurns;
                DailyTotalTokens = rec.DailyTotalTokens;
            }
        }
        catch { }
    }

    private void SaveDaily()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new DailyQuotaRecord(_todayUtc, DailyTurns, DailyTotalTokens), JsonOpts));
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch { }
    }
}
