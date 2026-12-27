using System.Text;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class VoiceAndMemoryTests
{
    [Fact]
    public void BuildWavHeader_WritesValidRiffWavePcm16kMonoHeader()
    {
        byte[] header = WinMmAudioRecorder.BuildWavHeader(32000, 16000, 1, 16);

        Assert.Equal(44, header.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal(36 + 32000, BitConverter.ToInt32(header, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(header, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(header, 12, 4));
        Assert.Equal(16, BitConverter.ToInt32(header, 16));
        Assert.Equal(1, BitConverter.ToInt16(header, 20)); // PCM
        Assert.Equal(1, BitConverter.ToInt16(header, 22)); // Mono
        Assert.Equal(16000, BitConverter.ToInt32(header, 24)); // Sample rate
        Assert.Equal(32000, BitConverter.ToInt32(header, 28)); // Byte rate
        Assert.Equal(2, BitConverter.ToInt16(header, 32)); // Block align
        Assert.Equal(16, BitConverter.ToInt16(header, 34)); // Bits/sample
        Assert.Equal("data", Encoding.ASCII.GetString(header, 36, 4));
        Assert.Equal(32000, BitConverter.ToInt32(header, 40));
    }

    [Theory]
    [InlineData("افتح كروم وابحث عن الطقس", "chrome")]
    [InlineData("Open Brave and search for weather today", "brave")]
    [InlineData("Open Microsoft Store and search Facebook", "msstore")]
    [InlineData("افتح نوتباد واكتب test", "notepad")]
    [InlineData("Just say hello", null)]
    public void DetectAppHint_HandlesArabicAndEnglish(string prompt, string? expected)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-mem-{Guid.NewGuid():N}");
        try
        {
            var store = new AppMemoryStore(temp);
            Assert.Equal(expected, store.DetectAppHint(prompt));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void EnsureStarterMemories_SeedsAndRetrievesTopRelevantSection()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-mem-{Guid.NewGuid():N}");
        try
        {
            var store = new AppMemoryStore(temp);
            store.EnsureStarterMemories();

            var retrieved = store.RetrieveRelevantSections("msstore", "search Facebook");
            Assert.Contains("enter", retrieved, StringComparison.Ordinal);
            Assert.True(retrieved.Length <= 1800);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
