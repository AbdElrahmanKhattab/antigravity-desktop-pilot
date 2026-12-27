using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class CommandsAndPortabilityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-cmd-port-{Guid.NewGuid():N}");

    public CommandsAndPortabilityTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData("/help", SlashCommandKind.Help)]
    [InlineData("  /?  ", SlashCommandKind.Help)]
    [InlineData("/NEW", SlashCommandKind.NewSession)]
    [InlineData("/reset", SlashCommandKind.NewSession)]
    [InlineData("/sensitive", SlashCommandKind.ToggleSensitive)]
    [InlineData("/privacy now", SlashCommandKind.ToggleSensitive)]
    [InlineData("/quota", SlashCommandKind.OpenQuota)]
    [InlineData("/usage", SlashCommandKind.OpenQuota)]
    [InlineData("/memory", SlashCommandKind.OpenMemory)]
    [InlineData("/mem", SlashCommandKind.OpenMemory)]
    [InlineData("/visual", SlashCommandKind.ToggleVisual)]
    [InlineData("/focus", SlashCommandKind.ToggleFocus)]
    [InlineData("/clear", SlashCommandKind.ClearOutput)]
    [InlineData("/cls", SlashCommandKind.ClearOutput)]
    public void SlashCommandRouter_Parses_All_Commands_And_Aliases(string input, SlashCommandKind expected)
    {
        Assert.Equal(expected, SlashCommandRouter.TryParse(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("open notepad")]
    [InlineData("افتح المتصفح")]
    [InlineData("/unknown")]
    [InlineData("hello /help")]
    public void SlashCommandRouter_Ignores_Normal_Prompts_And_Unknown_Commands(string? input)
    {
        Assert.Equal(SlashCommandKind.None, SlashCommandRouter.TryParse(input));
    }

    [Fact]
    public void ResolveDefaultAgyPath_Prefers_Valid_AGY_PATH_Environment_Override()
    {
        var previous = Environment.GetEnvironmentVariable("AGY_PATH");
        var fakeAgy = Path.Combine(_tempDir, "agy.exe");
        File.WriteAllText(fakeAgy, "stub");
        try
        {
            Environment.SetEnvironmentVariable("AGY_PATH", fakeAgy);
            var resolved = AcpSessionClient.ResolveDefaultAgyPath();
            Assert.Equal(fakeAgy, resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGY_PATH", previous);
        }
    }

    [Fact]
    public void ResolveDefaultAgyPath_Ignores_Missing_AGY_PATH_And_Returns_Portable_Path()
    {
        var previous = Environment.GetEnvironmentVariable("AGY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("AGY_PATH", Path.Combine(_tempDir, "does-not-exist-agy.exe"));
            var resolved = AcpSessionClient.ResolveDefaultAgyPath();
            Assert.False(string.IsNullOrWhiteSpace(resolved));
            Assert.DoesNotContain("does-not-exist-agy.exe", resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("agy.exe", resolved, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGY_PATH", previous);
        }
    }

    [Fact]
    public void AuditLogger_SensitiveMode_Keeps_Events_In_Ram_And_Wipes_On_End()
    {
        var logger = new AuditLogger(_tempDir);
        logger.BeginSensitiveSession();
        Assert.True(logger.IsSensitiveMode);

        logger.Log("mcp_tool_call", new JsonObject { ["tool"] = "look", ["secretTitle"] = "Private WhatsApp Chat" });
        logger.Log("mcp_tool_call", new JsonObject { ["tool"] = "act", ["note"] = "should_never_hit_disk" });

        var ringBeforeEnd = logger.GetSensitiveRingSnapshot();
        Assert.Equal(2, ringBeforeEnd.Count);

        logger.EndSensitiveSession(toolCallCount: 2);
        Assert.False(logger.IsSensitiveMode);
        Assert.Empty(logger.GetSensitiveRingSnapshot());

        var files = Directory.GetFiles(_tempDir, "audit-*.jsonl");
        Assert.Single(files);
        var diskContent = File.ReadAllText(files[0]);
        Assert.Contains("sensitive_session_started", diskContent);
        Assert.Contains("sensitive_session_ended", diskContent);
        Assert.Contains("\"toolCalls\":2", diskContent);
        Assert.DoesNotContain("Private WhatsApp Chat", diskContent);
        Assert.DoesNotContain("should_never_hit_disk", diskContent);
        Assert.DoesNotContain("mcp_tool_call", diskContent);

        // Normal logging resumes after sensitive session ends
        logger.Log("normal_event", new JsonObject { ["status"] = "ok" });
        var updatedDisk = File.ReadAllText(files[0]);
        Assert.Contains("normal_event", updatedDisk);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
