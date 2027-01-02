namespace DesktopPilot.Core.Voice;

public sealed record TaskCheckpoint(
    string OriginalGoal,
    string? ActiveAppName,
    long? ActiveHwnd,
    DateTimeOffset PausedAtUtc);

/// <summary>
/// Thread-safe checkpoint stack powering Hybrid Mid-Task Detour &amp; Auto-Resume.
/// When a user asks Pilot to handle an urgent side-task ("check email/calendar first then return to Blender"),
/// we inject [PRIORITY_DETOUR_AND_RESUME] into the live turn AND record a TaskCheckpoint here so if the model
/// finishes the detour and returns end_turn without resuming on its own, the host automatically pops &amp; resumes.
/// </summary>
public sealed class TaskDetourStack
{
    private readonly object _lock = new();
    private readonly Stack<TaskCheckpoint> _stack = new();

    public int Count
    {
        get { lock (_lock) return _stack.Count; }
    }

    public bool HasPendingResume => Count > 0;

    public void Push(TaskCheckpoint checkpoint)
    {
        lock (_lock)
        {
            // Prevent unbounded nesting (max 3 stacked detours)
            if (_stack.Count >= 3)
                return;
            _stack.Push(checkpoint);
        }
    }

    public TaskCheckpoint? Peek()
    {
        lock (_lock) return _stack.Count > 0 ? _stack.Peek() : null;
    }

    public bool TryPop(out TaskCheckpoint? checkpoint)
    {
        lock (_lock)
        {
            if (_stack.Count == 0)
            {
                checkpoint = null;
                return false;
            }
            checkpoint = _stack.Pop();
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock) _stack.Clear();
    }

    public static string BuildDetourInjectionText(string detourRequest, TaskCheckpoint checkpoint)
    {
        var appCtx = string.IsNullOrWhiteSpace(checkpoint.ActiveAppName)
            ? ""
            : $" (app: {checkpoint.ActiveAppName}{(checkpoint.ActiveHwnd > 0 ? $", hwnd={checkpoint.ActiveHwnd}" : "")})";

        return $"[PRIORITY_DETOUR_AND_RESUME]\n" +
               $"The user requested an urgent side-task first: \"{detourRequest}\"\n" +
               $"1. Pause your current step on \"{Truncate(checkpoint.OriginalGoal, 140)}\"{appCtx}.\n" +
               $"2. Complete the side-task now.\n" +
               $"3. Immediately return to and resume the paused task{appCtx} where you left off.";
    }

    public static string BuildAutoResumePrompt(TaskCheckpoint checkpoint)
    {
        var appCtx = string.IsNullOrWhiteSpace(checkpoint.ActiveAppName)
            ? ""
            : $" in {checkpoint.ActiveAppName}{(checkpoint.ActiveHwnd > 0 ? $" (hwnd={checkpoint.ActiveHwnd})" : "")}";

        return $"[AUTO_RESUME_PAUSED_TASK]\n" +
               $"Your side-task is complete. Now immediately resume your paused task{appCtx} from where you left off:\n" +
               $"{checkpoint.OriginalGoal}";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
