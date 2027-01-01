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

    [Theory]
    [InlineData("1.x")]
    [InlineData("Win11")]
    [InlineData("Desktop")]
    [InlineData("132.0.0.1")]
    [InlineData("v4.1.0")]
    [InlineData("1.0|beta")]
    [InlineData("1.0%7Ctest")]
    [InlineData("2026-01-15")]
    public void ParseSections_Preserves_NonV_Versions_Dates_And_Urls_Without_Misreading_Provenance(string version)
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("DemoApp", new AppMemorySection(
            "Sample Workflow",
            MemoryProvenance.VerifiedPc,
            version,
            "2026-12-29",
            "https://example.com/docs",
            "Step body."));

        var sections = store.GetSections("DemoApp");
        var sec = Assert.Single(sections);
        Assert.Equal(MemoryProvenance.VerifiedPc, sec.Provenance);
        Assert.Equal(version, sec.AppVersion);
        Assert.NotEqual("VERIFIED-PC", sec.AppVersion);
        Assert.Equal("2026-12-29", sec.LastVerifiedDate);
        Assert.Equal("https://example.com/docs", sec.SourceUrl);
    }

    [Fact]
    public void MarkStaleIfVersionChanged_Skips_Placeholders_And_Normalizes_LeadingV()
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("Placeholders", new AppMemorySection("W1", MemoryProvenance.VerifiedPc, "Win11", "2026-12-29", null, "b1"));
        store.SaveSection("Placeholders", new AppMemorySection("W2", MemoryProvenance.VerifiedPc, "1.x", "2026-12-29", null, "b2"));
        store.SaveSection("Placeholders", new AppMemorySection("W3", MemoryProvenance.VerifiedPc, "Desktop", "2026-12-29", null, "b3"));
        store.SaveSection("Placeholders", new AppMemorySection("W4", MemoryProvenance.VerifiedPc, "unknown", "2026-12-29", null, "b4"));

        Assert.Equal(0, store.MarkStaleIfVersionChanged("Placeholders", "11.2409.9.0"));

        store.SaveSection("Browser", new AppMemorySection("Nav", MemoryProvenance.VerifiedPc, "v132.0.0.1", "2026-12-29", null, "b"));
        Assert.Equal(0, store.MarkStaleIfVersionChanged("Browser", "132.0.0.1"));
        Assert.Equal(1, store.MarkStaleIfVersionChanged("Browser", "133.0.0.0"));
    }

    [Fact]
    public void LegacyFile_WithoutFormatMarker_Preserves_RawPercentSequences_And_Retrieval_DoesNotDoubleEscape()
    {
        var store = new AppMemoryStore(_tempDir);
        var legacyPath = store.GetAppFilePath("LegacyApp");
        File.WriteAllText(legacyPath,
            "# App Memory: LegacyApp\n\n" +
            "## [Workflow: Open Docs]\n" +
            "Provenance: [RESEARCHED | 1.0%25raw | 2026-12-20 | https://example.com/a%25b%7Cc]\n" +
            "Click Help.\n");

        var legacySections = store.GetSections("LegacyApp");
        var legacy = Assert.Single(legacySections);
        Assert.Equal("1.0%25raw", legacy.AppVersion);
        Assert.Equal("https://example.com/a%25b%7Cc", legacy.SourceUrl);

        // Save in v2 format with a URL containing %20 and %, verify disk is escaped once
        // while RetrieveRelevantSections returns the original unescaped URL.
        var originalUrl = "https://example.com/docs?q=a%20b&p=100%25";
        store.SaveSection("ModernApp", new AppMemorySection(
            "Search Docs",
            MemoryProvenance.Researched,
            "2.0|rc1",
            "2026-12-31",
            originalUrl,
            "Use Ctrl+K."));

        var rawDisk = File.ReadAllText(store.GetAppFilePath("ModernApp"));
        Assert.Contains("<!-- format: v2 -->", rawDisk);
        Assert.Contains("2.0%7Crc1", rawDisk);

        var retrieved = store.RetrieveRelevantSections("ModernApp", "Search Docs");
        Assert.Contains(originalUrl, retrieved);
        Assert.DoesNotContain("%2520", retrieved);
        Assert.Contains("2.0|rc1", retrieved);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
