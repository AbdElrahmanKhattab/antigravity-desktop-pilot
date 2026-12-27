namespace DesktopPilot.Core.Privacy;

public readonly record struct ScopeRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsValid => Width > 0 && Height > 0;

    public bool ContainsPoint(int px, int py, int tolerancePx = 0) =>
        IsValid &&
        px >= X - tolerancePx && px <= Right + tolerancePx &&
        py >= Y - tolerancePx && py <= Bottom + tolerancePx;

    public bool ContainsRect(ScopeRect inner, int tolerancePx = 4) =>
        IsValid && inner.IsValid &&
        inner.X >= X - tolerancePx &&
        inner.Y >= Y - tolerancePx &&
        inner.Right <= Right + tolerancePx &&
        inner.Bottom <= Bottom + tolerancePx;

    public bool Intersects(ScopeRect other) =>
        IsValid && other.IsValid &&
        X < other.Right && Right > other.X &&
        Y < other.Bottom && Bottom > other.Y;

    public ScopeRect Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);
}

public sealed record RedactionOptions
{
    public bool RedactPhones { get; init; } = true;
    public bool RedactEmails { get; init; } = true;
    public bool RedactUrls { get; init; } = true;
    public bool RedactCards { get; init; } = true;
    public bool RedactWindowTitle { get; init; } = true;
    public bool RedactSidebar { get; init; } = true;
    public bool RedactPrompts { get; init; }
    public IReadOnlyList<string> CustomTerms { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowTerms { get; init; } = Array.Empty<string>();
}

public sealed class SensitiveScope
{
    public required long Hwnd { get; init; }
    public string ProcessName { get; init; } = "";
    public int? RootElementIndex { get; set; }
    public string? RootAutomationId { get; init; }
    public ScopeRect Rect { get; set; }
    public ScopeRect InitialWindowRect { get; set; }
    public string? AnchorSignature { get; set; }
    public bool AllowImages { get; init; }
    public RedactionOptions RedactionOptions { get; init; } = new();
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public bool IsPaused { get; set; }
    public string? PauseReason { get; set; }
    public int ToolCallCount { get; set; }
}

public sealed class SensitiveSessionState
{
    private readonly object _lock = new();
    private SensitiveScope? _scope;

    public RedactionEngine Redactor { get; } = new();

    public bool IsActive
    {
        get { lock (_lock) return _scope is not null; }
    }

    public SensitiveScope? ActiveScope
    {
        get { lock (_lock) return _scope; }
    }

    public void Start(SensitiveScope scope)
    {
        lock (_lock)
        {
            Redactor.Clear();
            _scope = scope;
        }
    }

    public void Pause(string reason)
    {
        lock (_lock)
        {
            if (_scope is null) return;
            _scope.IsPaused = true;
            _scope.PauseReason = reason;
        }
    }

    public void Resume(ScopeRect? newRect = null, string? newAnchorSignature = null)
    {
        lock (_lock)
        {
            if (_scope is null) return;
            if (newRect is { IsValid: true } r) _scope.Rect = r;
            if (newAnchorSignature is not null) _scope.AnchorSignature = newAnchorSignature;
            _scope.IsPaused = false;
            _scope.PauseReason = null;
        }
    }

    public void ExpandRect(ScopeRect newRect)
    {
        lock (_lock)
        {
            if (_scope is null || !newRect.IsValid) return;
            _scope.Rect = newRect;
            _scope.IsPaused = false;
            _scope.PauseReason = null;
        }
    }

    public void RecomputeForWindowMove(ScopeRect currentWindowRect)
    {
        lock (_lock)
        {
            if (_scope is null || !currentWindowRect.IsValid || !_scope.InitialWindowRect.IsValid) return;
            int dx = currentWindowRect.X - _scope.InitialWindowRect.X;
            int dy = currentWindowRect.Y - _scope.InitialWindowRect.Y;
            if (dx != 0 || dy != 0)
            {
                _scope.Rect = _scope.Rect.Offset(dx, dy);
                _scope.InitialWindowRect = currentWindowRect;
            }
        }
    }

    public int IncrementToolCalls()
    {
        lock (_lock)
        {
            if (_scope is null) return 0;
            _scope.ToolCallCount++;
            return _scope.ToolCallCount;
        }
    }

    public int End()
    {
        lock (_lock)
        {
            int count = _scope?.ToolCallCount ?? 0;
            _scope = null;
            Redactor.Clear();
            return count;
        }
    }
}
