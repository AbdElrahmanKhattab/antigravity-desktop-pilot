using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class AuditLoggerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-audit-{Guid.NewGuid():N}");

    [Fact]
    public void Redacts_Sensitive_Fields_Recursively()
    {
        var logger = new AuditLogger(_tempDir);
        logger.Log("test_event", new JsonObject
        {
            ["tool"] = "act",
            ["password"] = "hunter2",
            ["nested"] = new JsonObject
            {
                ["text"] = "secret message",
                ["token"] = "tok_123456",
                ["hwnd"] = 12345
            }
        });

        var files = Directory.GetFiles(_tempDir, "audit-*.jsonl");
        Assert.Single(files);
        var content = File.ReadAllText(files[0]);
        Assert.DoesNotContain("hunter2", content);
        Assert.DoesNotContain("secret message", content);
        Assert.DoesNotContain("tok_123456", content);
        Assert.Contains("<redacted length=", content);
        Assert.Contains("12345", content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
