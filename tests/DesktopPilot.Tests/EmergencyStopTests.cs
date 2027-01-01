using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class EmergencyStopTests
{
    [Fact]
    public async Task Executes_BridgeStop_And_RevokeLeases_Synchronously_Before_First_Await()
    {
        using var coordinator = new EmergencyStopCoordinator();
        bool bridgeStopped = false;
        bool leasesRevoked = false;
        var cancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stopTask = coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => { bridgeStopped = true; leasesRevoked = true; },
            stopHandsFreeVoice: null,
            stopRecorder: null,
            clearOverlays: null,
            cancelAcpAsync: () => cancelGate.Task,
            isSensitiveActive: () => false,
            endSensitiveSessionAsync: null,
            fallbackClearSensitive: null,
            setStoppedUi: null,
            logStopped: null);

        // Must already be true before cancelGate completes!
        Assert.True(bridgeStopped);
        Assert.True(leasesRevoked);
        Assert.False(stopTask.IsCompleted);

        cancelGate.SetResult();
        var result = await stopTask;
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task Isolates_Faults_In_CancelAcp_Recorder_And_SensitiveEnd_Without_Skipping_Cleanup()
    {
        using var coordinator = new EmergencyStopCoordinator();
        bool bridgeStopped = false;
        bool overlaysCleared = false;
        bool fallbackSensitiveCleared = false;
        string finalUiState = "";
        int auditCalls = 0;

        var result = await coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => bridgeStopped = true,
            stopHandsFreeVoice: () => throw new InvalidOperationException("hands-free error"),
            stopRecorder: () => throw new InvalidOperationException("winmm device lost"),
            clearOverlays: () => overlaysCleared = true,
            cancelAcpAsync: () => throw new IOException("acp pipe closed"),
            isSensitiveActive: () => true,
            endSensitiveSessionAsync: () => throw new InvalidOperationException("reset failed"),
            fallbackClearSensitive: () => fallbackSensitiveCleared = true,
            setStoppedUi: () => finalUiState = "STOPPED",
            logStopped: _ => auditCalls++);

        Assert.True(bridgeStopped);
        Assert.True(overlaysCleared);
        Assert.True(fallbackSensitiveCleared);
        Assert.Equal("STOPPED", finalUiState);
        Assert.Equal(1, auditCalls);
        Assert.Equal(4, result.Errors.Count);
    }

    [Fact]
    public async Task Concurrent_And_Repeated_Triggers_Are_Idempotent_And_Final_State_Stays_STOPPED()
    {
        using var coordinator = new EmergencyStopCoordinator();
        var sensitiveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sensitiveActive = true;
        string uiState = "Sensitive";
        int stopBridgeCalls = 0;
        int endSensitiveCalls = 0;
        int auditCalls = 0;

        Func<Task> runStop = () => coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => Interlocked.Increment(ref stopBridgeCalls),
            stopHandsFreeVoice: () => { },
            stopRecorder: () => { },
            clearOverlays: () => { },
            cancelAcpAsync: () => Task.CompletedTask,
            isSensitiveActive: () => Volatile.Read(ref sensitiveActive),
            endSensitiveSessionAsync: async () =>
            {
                Interlocked.Increment(ref endSensitiveCalls);
                await sensitiveGate.Task;
                Volatile.Write(ref sensitiveActive, false);
                // Mimics App.EndSensitiveSessionAsync setting "Idle" before TriggerEmergencyStop sets "STOPPED".
                uiState = "Idle";
            },
            fallbackClearSensitive: () => Volatile.Write(ref sensitiveActive, false),
            setStoppedUi: () => uiState = "STOPPED",
            logStopped: _ => Interlocked.Increment(ref auditCalls));

        // Fire two overlapping Ctrl+Alt+F12 triggers while EndSensitiveSessionAsync is in-flight
        var first = runStop();
        var second = runStop();

        Assert.Equal(2, Volatile.Read(ref stopBridgeCalls));

        sensitiveGate.SetResult();
        await Task.WhenAll(first, second);

        // Fire a third sequential trigger (idempotent repeat)
        await runStop();

        Assert.False(sensitiveActive);
        Assert.Equal(1, endSensitiveCalls);
        Assert.Equal("STOPPED", uiState);
        Assert.Equal(3, auditCalls);
    }

    [Fact]
    public async Task Interrupted_MidReset_Releases_Gate_Runs_Fallback_And_Subsequent_Stop_Completes_With_STOPPED()
    {
        using var coordinator = new EmergencyStopCoordinator(asyncStepTimeout: TimeSpan.FromMilliseconds(120));
        var stuckResetTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool bridgeStopped = false;
        bool sensitiveActive = true;
        bool fallbackCleared = false;
        string uiState = "Sensitive";
        int auditCalls = 0;

        Task? delayedResetTask = null;

        // First stop hits a hung/interrupted EndSensitiveSessionAsync (e.g., ACP exited mid-reset).
        var firstResult = await coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => bridgeStopped = true,
            stopHandsFreeVoice: null,
            stopRecorder: null,
            clearOverlays: null,
            cancelAcpAsync: () => Task.CompletedTask,
            isSensitiveActive: () => sensitiveActive,
            endSensitiveSessionAsync: () =>
            {
                delayedResetTask = RunDelayedResetAsync();
                return delayedResetTask;

                async Task RunDelayedResetAsync()
                {
                    await stuckResetTcs.Task;
                    // Mirrors App.EndSensitiveSessionAsync: must NOT overwrite STOPPED if bridgeStopped is true.
                    if (!bridgeStopped)
                        uiState = "Idle";
                }
            },
            fallbackClearSensitive: () =>
            {
                fallbackCleared = true;
                sensitiveActive = false;
            },
            setStoppedUi: () => uiState = "STOPPED",
            logStopped: _ => auditCalls++);

        Assert.True(bridgeStopped);
        Assert.True(fallbackCleared);
        Assert.False(sensitiveActive);
        Assert.Equal("STOPPED", uiState);
        Assert.Contains(firstResult.Errors, e => e.Contains("sensitive_end: timed out", StringComparison.Ordinal));
        Assert.Equal(1, auditCalls);

        // Second Emergency Stop must complete promptly (gate was released despite hung reset).
        var secondTask = coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => bridgeStopped = true,
            stopHandsFreeVoice: null,
            stopRecorder: null,
            clearOverlays: null,
            cancelAcpAsync: () => Task.CompletedTask,
            isSensitiveActive: () => sensitiveActive,
            endSensitiveSessionAsync: null,
            fallbackClearSensitive: null,
            setStoppedUi: () => uiState = "STOPPED",
            logStopped: _ => auditCalls++);

        var completed = await Task.WhenAny(secondTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(secondTask, completed);
        var secondResult = await secondTask;
        Assert.Empty(secondResult.Errors);
        Assert.Equal(2, auditCalls);

        // Even after the delayed/stuck reset continuation completes, final UI state remains "STOPPED".
        Assert.NotNull(delayedResetTask);
        stuckResetTcs.SetResult();
        var delayedFinished = await Task.WhenAny(delayedResetTask!, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(delayedResetTask, delayedFinished);
        await delayedResetTask!;
        Assert.Equal("STOPPED", uiState);
    }

    [Fact]
    public async Task PendingResetWait_DoesNotInvalidateAcp_When_NewSession_Already_Recovered()
    {
        var stalledReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? currentResetMarker = stalledReset.Task;
        int invalidateCalls = 0;

        // Start waiter against stalledReset, then simulate a successful "+ New" clearing the marker before timeout.
        var waitTask = EmergencyStopCoordinator.WaitPendingResetAsync(
            stalledReset.Task,
            getCurrentReset: () => currentResetMarker,
            clearIfCurrent: t => { if (ReferenceEquals(currentResetMarker, t)) currentResetMarker = null; },
            invalidateAcpAsync: () => { invalidateCalls++; return Task.CompletedTask; },
            timeout: TimeSpan.FromMilliseconds(120));

        await Task.Delay(25);
        currentResetMarker = null; // "+ New" succeeded and cleared stale marker

        var outcome = await waitTask;
        Assert.Equal(PendingResetWaitOutcome.SupersededBeforeTimeout, outcome);
        Assert.Equal(0, invalidateCalls);

        // Contrast: when stalledReset STILL owns the marker at timeout, ACP IS invalidated and marker cleared.
        currentResetMarker = stalledReset.Task;
        var ownedOutcome = await EmergencyStopCoordinator.WaitPendingResetAsync(
            stalledReset.Task,
            getCurrentReset: () => currentResetMarker,
            clearIfCurrent: t => { if (ReferenceEquals(currentResetMarker, t)) currentResetMarker = null; },
            invalidateAcpAsync: () => { invalidateCalls++; return Task.CompletedTask; },
            timeout: TimeSpan.FromMilliseconds(60));

        Assert.Equal(PendingResetWaitOutcome.TimedOutAndInvalidated, ownedOutcome);
        Assert.Null(currentResetMarker);
        Assert.Equal(1, invalidateCalls);
    }

    [Fact]
    public async Task WaitForCleanupIdleAsync_Blocks_PromptAdmission_Until_QueuedStopCleanup_Completes()
    {
        using var coordinator = new EmergencyStopCoordinator(asyncStepTimeout: TimeSpan.FromSeconds(2));
        var cancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelCompleted = false;

        var stopTask = coordinator.ExecuteAsync(
            stopBridgeAndRevokeLeases: () => { },
            stopHandsFreeVoice: null,
            stopRecorder: null,
            clearOverlays: null,
            cancelAcpAsync: async () =>
            {
                await cancelGate.Task;
                cancelCompleted = true;
            },
            isSensitiveActive: () => false,
            endSensitiveSessionAsync: null,
            fallbackClearSensitive: null,
            setStoppedUi: null,
            logStopped: null);

        var admitTask = coordinator.WaitForCleanupIdleAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);
        Assert.False(admitTask.IsCompleted);

        cancelGate.SetResult();
        await stopTask;
        Assert.True(await admitTask);
        Assert.True(cancelCompleted);
    }
}
