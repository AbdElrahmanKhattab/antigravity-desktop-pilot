namespace DesktopPilot.Core.Safety;

public sealed record EmergencyStopResult(
    long Sequence,
    IReadOnlyList<string> Errors);

public enum PendingResetWaitOutcome
{
    Completed,
    TimedOutAndInvalidated,
    SupersededBeforeTimeout
}

/// <summary>
/// Executes Emergency Stop in strict safety-first order with per-step fault isolation
/// and concurrency/idempotency guarantees:
/// 1. Local hard-stop actions run synchronously BEFORE the first await.
/// 2. Async cleanup (ACP cancel, Sensitive Session teardown) is serialized so overlapping
///    triggers never throw, deadlock, or allow an earlier EndSensitiveSessionAsync() "Idle"
///    update to overwrite the final "STOPPED" state.
/// </summary>
public sealed class EmergencyStopCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultAsyncStepTimeout = TimeSpan.FromSeconds(4);

    private readonly SemaphoreSlim _asyncGate = new(1, 1);
    private readonly TimeSpan _asyncStepTimeout;
    private long _sequence;

    public long CurrentSequence => Volatile.Read(ref _sequence);

    public EmergencyStopCoordinator(TimeSpan? asyncStepTimeout = null)
    {
        var timeout = asyncStepTimeout ?? DefaultAsyncStepTimeout;
        _asyncStepTimeout = timeout > TimeSpan.Zero ? timeout : DefaultAsyncStepTimeout;
    }

    /// <summary>
    /// Waits (bounded by timeout) until all earlier Emergency Stop async cleanups have finished,
    /// so a newly admitted prompt cannot be canceled by a queued stop still running cleanup.
    /// </summary>
    public async Task<bool> WaitForCleanupIdleAsync(TimeSpan? timeout = null)
    {
        var waitTimeout = timeout ?? TimeSpan.FromSeconds(5);
        if (!await _asyncGate.WaitAsync(waitTimeout).ConfigureAwait(false))
            return false;
        _asyncGate.Release();
        return true;
    }

    /// <summary>
    /// Awaits a pending sensitive-session reset with a timeout. Only clears the marker and invalidates
    /// ACP when <paramref name="pendingReset"/> still owns the current reset marker on timeout;
    /// if a newer New-session recovery already cleared or replaced it, returns without invalidating ACP.
    /// </summary>
    public static async Task<PendingResetWaitOutcome> WaitPendingResetAsync(
        Task pendingReset,
        Func<Task?> getCurrentReset,
        Action<Task> clearIfCurrent,
        Func<Task> invalidateAcpAsync,
        TimeSpan timeout)
    {
        using var delayCts = new CancellationTokenSource();
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var completed = await Task.WhenAny(pendingReset, delayTask).ConfigureAwait(false);
        if (completed == pendingReset)
        {
            delayCts.Cancel();
            try { await pendingReset.ConfigureAwait(false); } catch { }
            return PendingResetWaitOutcome.Completed;
        }

        // Timed out: only invalidate if pendingReset is STILL the active reset marker.
        if (!ReferenceEquals(getCurrentReset(), pendingReset))
            return PendingResetWaitOutcome.SupersededBeforeTimeout;

        clearIfCurrent(pendingReset);
        try { await invalidateAcpAsync().ConfigureAwait(false); } catch { }
        return PendingResetWaitOutcome.TimedOutAndInvalidated;
    }

    public async Task<EmergencyStopResult> ExecuteAsync(
        Action? stopBridgeAndRevokeLeases,
        Action? stopHandsFreeVoice,
        Action? stopRecorder,
        Action? clearOverlays,
        Func<Task>? cancelAcpAsync,
        Func<bool>? isSensitiveActive,
        Func<Task>? endSensitiveSessionAsync,
        Action? fallbackClearSensitive,
        Action? setStoppedUi,
        Action<IReadOnlyList<string>>? logStopped)
    {
        var seq = Interlocked.Increment(ref _sequence);
        var errors = new List<string>();

        // Phase 1: Synchronous, never-throwing local hard stop BEFORE the first await.
        RunIsolated(errors, "bridge_stop", stopBridgeAndRevokeLeases);
        RunIsolated(errors, "hands_free_stop", stopHandsFreeVoice);
        RunIsolated(errors, "recorder_stop", stopRecorder);
        RunIsolated(errors, "clear_overlays", clearOverlays);

        // Phase 2: Serialized, time-bounded async cleanup so an interrupted/hung session reset
        // can never permanently hold _asyncGate or block subsequent Emergency Stops.
        await _asyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunIsolatedAsync(errors, "acp_cancel", cancelAcpAsync, _asyncStepTimeout).ConfigureAwait(false);

            bool sensitiveActive = false;
            try
            {
                sensitiveActive = isSensitiveActive?.Invoke() == true;
            }
            catch (Exception ex)
            {
                errors.Add($"sensitive_check: {ex.Message}");
                sensitiveActive = true; // fail-safe: attempt cleanup
            }

            if (sensitiveActive)
            {
                bool endedCleanly = await RunIsolatedAsync(errors, "sensitive_end", endSensitiveSessionAsync, _asyncStepTimeout).ConfigureAwait(false);
                if (!endedCleanly)
                {
                    RunIsolated(errors, "sensitive_fallback", fallbackClearSensitive);
                }
            }

            // Re-assert clear visuals & final STOPPED UI AFTER EndSensitiveSessionAsync (which sets Idle).
            RunIsolated(errors, "clear_overlays_post", clearOverlays);
            RunIsolated(errors, "set_stopped_ui", setStoppedUi);
            RunIsolated(errors, "audit_log", () => logStopped?.Invoke(errors));
        }
        finally
        {
            _asyncGate.Release();
        }

        return new EmergencyStopResult(seq, errors);
    }

    private static void RunIsolated(List<string> errors, string stepName, Action? action)
    {
        if (action is null) return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            errors.Add($"{stepName}: {ex.Message}");
        }
    }

    private static async Task<bool> RunIsolatedAsync(List<string> errors, string stepName, Func<Task>? action, TimeSpan timeout)
    {
        if (action is null) return true;
        try
        {
            var task = action();
            if (task is null) return true;

            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(timeout, delayCts.Token);
            var completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            if (completed != task)
            {
                errors.Add($"{stepName}: timed out after {(int)timeout.TotalMilliseconds}ms");
                // Observe any late exception so a timed-out task never triggers UnobservedTaskException.
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return false;
            }

            delayCts.Cancel();
            await task.ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"{stepName}: {ex.Message}");
            return false;
        }
    }

    public void Dispose() => _asyncGate.Dispose();
}
