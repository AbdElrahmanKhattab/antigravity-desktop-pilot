namespace DesktopPilot.Core.Safety;

public sealed record EmergencyStopResult(
    long Sequence,
    IReadOnlyList<string> Errors);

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
    private readonly SemaphoreSlim _asyncGate = new(1, 1);
    private long _sequence;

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

        // Phase 2: Serialized async cleanup so concurrent triggers never deadlock or race UI state.
        await _asyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RunIsolatedAsync(errors, "acp_cancel", cancelAcpAsync).ConfigureAwait(false);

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
                bool endedCleanly = await RunIsolatedAsync(errors, "sensitive_end", endSensitiveSessionAsync).ConfigureAwait(false);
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

    private static async Task<bool> RunIsolatedAsync(List<string> errors, string stepName, Func<Task>? action)
    {
        if (action is null) return true;
        try
        {
            await action().ConfigureAwait(false);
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
