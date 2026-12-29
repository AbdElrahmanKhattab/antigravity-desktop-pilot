using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Memory;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class SpeedStep1Tests
{
    [Fact]
    public void TurnTelemetryRecorder_Measures_Startup_FirstToken_Tools_And_LlmGaps()
    {
        var rec = new TurnTelemetryRecorder(coldStart: true);
        rec.MarkAcpStartupFinished(1200, wasColdStart: true);
        rec.MarkFirstModelActivity();
        rec.RecordLlmWaitGap(3500);
        rec.RecordToolExecution("look", 180);
        rec.RecordLlmWaitGap(2500);
        rec.RecordToolExecution("act", 220);
        rec.RecordFetchUsage(950);

        var snap = rec.Snapshot();
        Assert.True(snap.ColdStart);
        Assert.Equal(1200, snap.AcpStartMs);
        Assert.NotNull(snap.FirstTokenMs);
        Assert.Equal(400, snap.TotalToolMs);
        Assert.Equal(3000, snap.AvgLlmGapMs);
        Assert.Equal(950, snap.FetchUsageMs);
        Assert.Equal(2, snap.Tools.Count);
        Assert.Equal(2, snap.LlmGapsMs.Count);
    }

    [Fact]
    public void AppMemoryStore_Excludes_Stale_Workflows_By_Default()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-stale-{Guid.NewGuid():N}");
        var store = new AppMemoryStore(tempDir);
        store.SaveSection("brave", new AppMemorySection("Navigate and Search", MemoryProvenance.Researched, "1.x", "2026-12-28", null, "Launch brave directly."));
        store.SaveSection("brave", new AppMemorySection("Old 2048 Trick", MemoryProvenance.Stale, "1.x", "2026-12-20", null, "Outdated 24-step hack."));

        var autoInjected = store.RetrieveRelevantSections("brave", "2048 navigate");
        Assert.Contains("Navigate and Search", autoInjected);
        Assert.DoesNotContain("Old 2048 Trick", autoInjected);

        var explicitAll = store.RetrieveRelevantSections("brave", "2048 navigate", includeStale: true);
        Assert.Contains("Old 2048 Trick", explicitAll);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public void TaskAnalyticsStore_Persists_Telemetry_Fields_And_Reads_Legacy_Lines()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"dp-tele-{Guid.NewGuid():N}.jsonl");
        // Write a legacy line (without telemetry fields)
        File.WriteAllText(tempFile,
            "{\"TimestampUtc\":\"2026-12-28T10:00:00Z\",\"ModelId\":\"gemini-helium-low\",\"PromptPreview\":\"legacy\",\"DurationMs\":12000,\"ToolCalls\":2,\"InputTokens\":1000,\"CachedReadTokens\":500,\"OutputTokens\":100,\"ThoughtTokens\":50,\"TotalTokens\":1600,\"Delta5hPercent\":null,\"DeltaWeeklyPercent\":null,\"Remaining5hPercent\":null,\"RemainingWeeklyPercent\":null,\"StopReason\":\"end_turn\"}\n");

        var store = new TaskAnalyticsStore(tempFile);
        store.Append(new TaskAnalyticsEntry(
            DateTime.UtcNow, "gemini-helium-low", "with telemetry", 18500, 3, 5000, 2000, 300, 120, 7300,
            0.1, 0.0, 90.0, 95.0, "end_turn",
            FirstTokenMs: 2400, AcpStartMs: 0, ColdStart: false, TotalToolMs: 420, AvgLlmGapMs: 4100, FetchUsageMs: 1100));

        var all = store.LoadAll();
        Assert.Equal(2, all.Count);
        Assert.Null(all[0].FirstTokenMs);
        Assert.Equal(2400, all[1].FirstTokenMs);
        Assert.Equal(420, all[1].TotalToolMs);
        Assert.Equal(4100, all[1].AvgLlmGapMs);
        Assert.Equal(1100, all[1].FetchUsageMs);

        if (File.Exists(tempFile)) File.Delete(tempFile);
    }

    [Fact]
    public void OperationalRules_Allows_Adaptive_Brain_Decided_Bursts_And_Avoids_Redundant_Looks()
    {
        Assert.DoesNotContain("NEVER fire 10–16 blind keys", AcpSessionClient.OperationalRules);
        Assert.Contains("8–16", AcpSessionClient.OperationalRules);
        Assert.Contains("NO REDUNDANT LOOKS", AcpSessionClient.OperationalRules);
    }
}
