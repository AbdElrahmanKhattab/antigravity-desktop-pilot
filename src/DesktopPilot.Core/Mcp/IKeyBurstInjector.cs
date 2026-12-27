namespace DesktopPilot.Core.Mcp;

public sealed record KeyBurstResult(
    int KeysSent,
    bool AbortedByFocusChange,
    bool AbortedByStop,
    string? Error = null);

public interface IKeyBurstInjector
{
    Task<KeyBurstResult> SendBurstAsync(
        long targetHwnd,
        IReadOnlyList<string> keys,
        int delayMs,
        Func<bool> isStopped,
        CancellationToken ct = default);
}
