namespace DesktopPilot.Core.Mcp;

public enum MouseBurstKind
{
    Click,
    DoubleClick,
    RightClick,
    Drag,
    Scroll
}

public sealed record MouseBurstStep(
    MouseBurstKind Kind,
    int ScreenX,
    int ScreenY,
    int? ToScreenX = null,
    int? ToScreenY = null,
    int ScrollX = 0,
    int ScrollY = 0);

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
