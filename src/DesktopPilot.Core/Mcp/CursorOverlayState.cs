namespace DesktopPilot.Core.Mcp;

public enum CursorShape
{
    Arrow,
    IBeam,
    Hand,
    Eye,
    Thinking
}

public enum CursorMood
{
    Acting,
    Thinking,
    Vision,
    Confirm,
    Done,
    Error,
    Sensitive
}

public static class PilotOverlayTheme
{
    // Official Antigravity Desktop Pilot palette (cyan / indigo / semantic states)
    public static string AccentHex(CursorMood mood) => mood switch
    {
        CursorMood.Thinking => "#818CF8",  // Indigo violet
        CursorMood.Vision => "#22D3EE",    // Bright cyan
        CursorMood.Confirm => "#F59E0B",   // Amber
        CursorMood.Done => "#10B981",      // Emerald
        CursorMood.Error => "#F43F5E",     // Rose crimson
        CursorMood.Sensitive => "#A855F7", // Purple
        _ => "#38BDF8"                     // Electric sky cyan (default Acting)
    };
}

public static class CursorMorphResolver
{
    public static CursorShape FromControlType(string? controlType, bool isVisionActive = false) =>
        Resolve(controlType, verb: null, isVisionActive ? CursorMood.Vision : CursorMood.Acting);

    public static CursorShape Resolve(string? controlType, string? verb, CursorMood mood)
    {
        if (mood == CursorMood.Vision) return CursorShape.Eye;
        if (mood == CursorMood.Thinking) return CursorShape.Thinking;

        if (!string.IsNullOrWhiteSpace(verb))
        {
            var v = verb.Trim().ToLowerInvariant();
            if (v is "type" or "typetext" or "key" or "keys" or "key_burst")
                return CursorShape.IBeam;
            if (v is "click" or "double-click" or "double_click" or "right-click" or "right_click" or "press")
                return CursorShape.Hand;
        }

        if (string.IsNullOrWhiteSpace(controlType)) return CursorShape.Arrow;

        var norm = controlType.Trim().ToLowerInvariant();
        if (norm.StartsWith("controltype.", StringComparison.Ordinal))
            norm = norm["controltype.".Length..];

        return norm switch
        {
            "edit" or "document" or "documentcontrol" or "richedit" or "textedit" or "combobox" => CursorShape.IBeam,
            "button" or "hyperlink" or "link" or "menuitem" or "tabitem" or "checkbox" or "radiobutton" or "splitbutton" or "togglebutton" => CursorShape.Hand,
            _ => CursorShape.Arrow
        };
    }
}

public readonly record struct CursorPoint(double X, double Y);

public sealed class CursorArcFlight
{
    public const int MinDurationMs = 250;
    public const int MaxDurationMs = 450;

    public CursorPoint Start { get; }
    public CursorPoint Control { get; }
    public CursorPoint End { get; }
    public int DurationMs { get; }

    public CursorArcFlight(CursorPoint start, CursorPoint end, int? durationOverrideMs = null)
    {
        Start = start;
        End = end;

        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        // Adaptive flight duration (250-450 ms) matching smooth physical feel
        DurationMs = durationOverrideMs.HasValue
            ? Math.Clamp(durationOverrideMs.Value, 80, 1500)
            : Math.Clamp((int)Math.Round(250 + dist * 0.22), MinDurationMs, MaxDurationMs);

        // Subtle perpendicular arc bow (~12% of distance, capped at 72px)
        double bow = Math.Min(72.0, dist * 0.12);
        double midX = (start.X + end.X) / 2.0;
        double midY = (start.Y + end.Y) / 2.0;

        if (dist > 1.0)
        {
            double nx = -dy / dist;
            double ny = dx / dist;
            // Prefer bowing slightly upward when moving horizontally
            if (ny > 0) { nx = -nx; ny = -ny; }
            Control = new CursorPoint(midX + nx * bow, midY + ny * bow);
        }
        else
        {
            Control = new CursorPoint(midX, midY);
        }
    }

    public CursorPoint Sample(double rawProgress)
    {
        double t = Math.Clamp(rawProgress, 0.0, 1.0);
        // Cubic ease-out
        double e = 1.0 - Math.Pow(1.0 - t, 3.0);
        double omt = 1.0 - e;

        double x = (omt * omt * Start.X) + (2.0 * omt * e * Control.X) + (e * e * End.X);
        double y = (omt * omt * Start.Y) + (2.0 * omt * e * Control.Y) + (e * e * End.Y);
        return new CursorPoint(x, y);
    }
}

public sealed class CursorTrailBuffer
{
    public const int DefaultMaxPoints = 14;
    private readonly int _maxPoints;
    private readonly Queue<CursorPoint> _points = new();

    public CursorTrailBuffer(int maxPoints = DefaultMaxPoints)
    {
        _maxPoints = Math.Max(2, maxPoints);
    }

    public int Count => _points.Count;

    public void Add(CursorPoint pt)
    {
        _points.Enqueue(pt);
        while (_points.Count > _maxPoints)
            _points.Dequeue();
    }

    public IReadOnlyList<CursorPoint> Snapshot() => _points.ToArray();

    public void Clear() => _points.Clear();
}

/// <summary>
/// Detects a physical double-Esc press within 1000 ms while ignoring synthetic Esc presses
/// sent by DesktopPilot itself.
/// </summary>
public sealed class DoubleEscDetector
{
    public const int WindowMs = 1000;
    private DateTimeOffset? _firstPressUtc;
    private DateTimeOffset _ignoreUntilUtc = DateTimeOffset.MinValue;

    public void MarkSyntheticEscSent(DateTimeOffset nowUtc, int suppressMs = 300)
    {
        _ignoreUntilUtc = nowUtc.AddMilliseconds(Math.Max(50, suppressMs));
    }

    public bool RecordEscPress(DateTimeOffset nowUtc)
    {
        if (nowUtc <= _ignoreUntilUtc)
            return false;

        if (_firstPressUtc is { } first && (nowUtc - first).TotalMilliseconds <= WindowMs)
        {
            _firstPressUtc = null;
            return true;
        }

        _firstPressUtc = nowUtc;
        return false;
    }

    public void Reset()
    {
        _firstPressUtc = null;
        _ignoreUntilUtc = DateTimeOffset.MinValue;
    }
}
