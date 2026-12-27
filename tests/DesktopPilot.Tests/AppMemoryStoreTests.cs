using DesktopPilot.Core.Memory;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class AppMemoryStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-mem-{Guid.NewGuid():N}");

    [Fact]
    public void Retrieves_Only_Relevant_Sections_And_Marks_Stale_On_Version_Change()
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("CapCut", new AppMemorySection("Export Timeline", MemoryProvenance.VerifiedPc, "v4.1.0", "2026-12-20", null, "Press Ctrl+E then click Export."));
        store.SaveSection("CapCut", new AppMemorySection("Import Media", MemoryProvenance.Researched, "v4.1.0", "2026-12-20", "https://example.com", "Press Ctrl+I to import."));
        store.SaveSection("CapCut", new AppMemorySection("Audio Fade", MemoryProvenance.Inferred, "v4.1.0", "2026-12-20", null, "Drag fade handle."));

        var retrieved = store.RetrieveRelevantSections("CapCut", "export timeline", maxChars: 400);
        Assert.Contains("Export Timeline", retrieved);
        Assert.DoesNotContain("Audio Fade", retrieved);

        int staleCount = store.MarkStaleIfVersionChanged("CapCut", "v4.2.0");
        Assert.Equal(1, staleCount);
        var after = File.ReadAllText(store.GetAppFilePath("CapCut"));
        Assert.Contains("[STALE | v4.1.0", after);
    }

    [Fact]
    public void Rejects_Secrets_In_Memory()
    {
        var store = new AppMemoryStore(_tempDir);
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveSection("Notepad", new AppMemorySection("Leak", MemoryProvenance.Inferred, "v1.0", "2026-12-20", null, "Use sk-1234567890abcdefghij12345")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
