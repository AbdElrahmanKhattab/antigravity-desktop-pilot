namespace DesktopPilot.Core.Mcp;

public sealed record KeyBurstResult(
    int KeysSent,
    bool AbortedByFocusChange,
    bool AbortedByStop,
    string? Error = null);

public readonly record struct KeyBurstDescriptor(ushort VirtualKey, bool IsExtended);

public static class KeyBurstKeyMap
{
    public const int RecommendedHoldMs = 35;

    private static readonly Dictionary<string, KeyBurstDescriptor> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["up"] = new(0x26, true),
        ["down"] = new(0x28, true),
        ["left"] = new(0x25, true),
        ["right"] = new(0x27, true),
        ["space"] = new(0x20, false),
        ["tab"] = new(0x09, false),
        ["pageup"] = new(0x21, true),
        ["pagedown"] = new(0x22, true),
        ["home"] = new(0x24, true),
        ["end"] = new(0x23, true),
        ["w"] = new(0x57, false),
        ["a"] = new(0x41, false),
        ["s"] = new(0x53, false),
        ["d"] = new(0x44, false)
    };

    public static bool TryResolve(string key, out KeyBurstDescriptor descriptor) =>
        Map.TryGetValue(key.Trim(), out descriptor);
}

public interface IKeyBurstInjector
{
    Task<KeyBurstResult> SendBurstAsync(
        long targetHwnd,
        IReadOnlyList<string> keys,
        int delayMs,
        Func<bool> isStopped,
        CancellationToken ct = default);
}
