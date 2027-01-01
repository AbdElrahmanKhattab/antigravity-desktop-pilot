using System.Globalization;

namespace DesktopPilot.Core.Mcp;

public enum MouseBurstKind
{
    Click,
    DoubleClick,
    RightClick,
    Drag,
    Scroll,
    Wait,
    WaitChange
}

public sealed record MouseBurstStep(
    MouseBurstKind Kind,
    int ScreenX,
    int ScreenY,
    int? ToScreenX = null,
    int? ToScreenY = null,
    int ScrollX = 0,
    int ScrollY = 0,
    int DurationMs = 0,
    int TimeoutMs = 10000,
    int ColorDiffThreshold = 28,
    string? ExpectColor = null);

public sealed record MouseBurstPulse(
    int ScreenX,
    int ScreenY,
    int StepIndex,
    int TotalSteps,
    string Verb);

public sealed record MouseBurstResult(
    int ExecutedSteps,
    int? FailedStepIndex,
    bool AbortedByFocusChange,
    bool AbortedByStop,
    string? Reason = null);

public static class PixelColorMatcher
{
    public static bool ExceedsColorDiff(byte r0, byte g0, byte b0, byte r1, byte g1, byte b1, int threshold = 28)
    {
        int clamped = Math.Clamp(threshold, 5, 200);
        int dr = Math.Abs(r1 - r0);
        int dg = Math.Abs(g1 - g0);
        int db = Math.Abs(b1 - b0);
        int maxDelta = Math.Max(dr, Math.Max(dg, db));
        return maxDelta >= clamped || (dr + dg + db) >= clamped * 2;
    }

    public static bool MatchesExpectColor(byte r, byte g, byte b, string? expectColor)
    {
        if (string.IsNullOrWhiteSpace(expectColor)) return false;
        var norm = expectColor.Trim().ToLowerInvariant();

        if (norm.StartsWith('#') && norm.Length == 7 &&
            byte.TryParse(norm.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte tr) &&
            byte.TryParse(norm.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte tg) &&
            byte.TryParse(norm.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte tb))
        {
            return Math.Abs(r - tr) <= 35 && Math.Abs(g - tg) <= 35 && Math.Abs(b - tb) <= 35;
        }

        return norm switch
        {
            "green" or "lime" or "emerald" => g >= 110 && g > r + 35 && g > b + 35,
            "red" or "crimson" => r >= 130 && r > g + 35 && r > b + 35,
            "blue" or "cyan" => b >= 120 && b > r + 30 && b > g + 15,
            "yellow" or "gold" => r >= 165 && g >= 145 && b <= 115,
            "white" => r >= 220 && g >= 220 && b >= 220,
            "black" => r <= 45 && g <= 45 && b <= 45,
            _ => false
        };
    }
}

public interface IMouseBurstInjector
{
    Task<MouseBurstResult> SendBurstAsync(
        long targetHwnd,
        IReadOnlyList<MouseBurstStep> steps,
        int paceMs,
        Func<bool> isStopped,
        Action<MouseBurstPulse>? onStepExecuted = null,
        CancellationToken ct = default);
}
