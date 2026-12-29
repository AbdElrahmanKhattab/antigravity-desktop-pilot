using System.Diagnostics;

namespace DesktopPilot.Core.Acp;

public sealed record ToolTimingSpan(string ToolName, long DurationMs);

public sealed record TurnTelemetrySnapshot(
    bool ColdStart,
    long AcpStartMs,
    long? FirstTokenMs,
    long TotalToolMs,
    long AvgLlmGapMs,
    long? FetchUsageMs,
    long TotalTurnMs,
    IReadOnlyList<ToolTimingSpan> Tools,
    IReadOnlyList<long> LlmGapsMs);

/// <summary>
/// Records per-phase millisecond timings across a single Desktop Pilot turn so latency
/// optimizations are backed by hard measurements rather than guesswork.
/// </summary>
public sealed class TurnTelemetryRecorder
{
    private readonly object _lock = new();
    private readonly Stopwatch _sw;
    private readonly List<ToolTimingSpan> _tools = new();
    private readonly List<long> _llmGaps = new();
    private long _lastEventMarkMs;
    private long _acpStartMs;
    private long? _firstTokenMs;
    private long? _fetchUsageMs;
    private bool _coldStart;

    public TurnTelemetryRecorder(bool coldStart = false)
    {
        _coldStart = coldStart;
        _sw = Stopwatch.StartNew();
        _lastEventMarkMs = 0;
    }

    public void MarkAcpStartupFinished(long durationMs, bool wasColdStart)
    {
        lock (_lock)
        {
            _acpStartMs = Math.Max(0, durationMs);
            _coldStart = wasColdStart;
            _lastEventMarkMs = _sw.ElapsedMilliseconds;
        }
    }

    public void MarkFirstModelActivity()
    {
        lock (_lock)
        {
            long now = _sw.ElapsedMilliseconds;
            if (!_firstTokenMs.HasValue)
            {
                _firstTokenMs = Math.Max(0, now - _acpStartMs);
            }
        }
    }

    public void RecordLlmWaitGap(long? explicitMs = null)
    {
        lock (_lock)
        {
            long now = _sw.ElapsedMilliseconds;
            long gap = explicitMs ?? Math.Max(0, now - _lastEventMarkMs);
            _llmGaps.Add(gap);
            _lastEventMarkMs = now;
        }
    }

    public void RecordToolExecution(string toolName, long durationMs)
    {
        lock (_lock)
        {
            _tools.Add(new ToolTimingSpan(toolName, Math.Max(0, durationMs)));
            _lastEventMarkMs = _sw.ElapsedMilliseconds;
        }
    }

    public void RecordFetchUsage(long durationMs)
    {
        lock (_lock)
        {
            _fetchUsageMs = Math.Max(0, durationMs);
        }
    }

    public TurnTelemetrySnapshot Snapshot()
    {
        lock (_lock)
        {
            long totalToolMs = _tools.Sum(t => t.DurationMs);
            long avgGap = _llmGaps.Count > 0 ? (long)Math.Round(_llmGaps.Average()) : 0;
            return new TurnTelemetrySnapshot(
                _coldStart,
                _acpStartMs,
                _firstTokenMs,
                totalToolMs,
                avgGap,
                _fetchUsageMs,
                _sw.ElapsedMilliseconds,
                _tools.ToArray(),
                _llmGaps.ToArray());
        }
    }
}
