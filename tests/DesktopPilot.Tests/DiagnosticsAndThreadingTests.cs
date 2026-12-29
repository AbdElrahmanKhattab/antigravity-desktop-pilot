using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class DiagnosticsAndThreadingTests
{
    private sealed class SimpleBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var tool = @params?["name"]?.GetValue<string?>() ?? "";
            if (tool == "look")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["hwnd"] = 444,
                            ["frame"] = new JsonArray(0, 0, 1000, 700),
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 1, ["role"] = "Button", ["name"] = "OK", ["bounds"] = new JsonArray(100, 100, 80, 30) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" })
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "acted" }) }
            });
        }
    }

    [Fact]
    public void DiagnosticErrorLogger_Writes_Detailed_File_With_Component_And_Origin()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-errlog-{Guid.NewGuid():N}");
        var logger = new DiagnosticErrorLogger(tempDir);

        try
        {
            throw new InvalidOperationException("Simulated cross-thread access error");
        }
        catch (Exception ex)
        {
            var summary = logger.Log("SyncHudState", ex, "unit-test");
            Assert.Contains("SyncHudState", summary);
            Assert.Contains("InvalidOperationException", summary);
            Assert.Equal(1, logger.ErrorCount);
            Assert.Equal(summary, logger.LastErrorSummary);
            Assert.True(File.Exists(logger.CurrentLogFilePath));

            var content = File.ReadAllText(logger.CurrentLogFilePath);
            Assert.Contains("COMPONENT  : SyncHudState", content);
            Assert.Contains("Simulated cross-thread access error", content);
            Assert.Contains("DiagnosticsAndThreadingTests.cs", content);
        }

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_Survives_Throwing_OverlayIntent_Subscriber_Without_Breaking_ToolCall()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-safe-ov-{Guid.NewGuid():N}");
        var prevShared = DiagnosticErrorLogger.Shared;
        var testLogger = new DiagnosticErrorLogger(tempDir);
        DiagnosticErrorLogger.Shared = testLogger;

        try
        {
            await using var server = new McpBridgeServer(new SimpleBackend(), new SafetyPolicy(), new AuditLogger(tempDir));
            server.OverlayIntentRaised += _ => throw new InvalidOperationException("Simulated UI thread error");

            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 444 } }
            }, CancellationToken.None);

            var actResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 444,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[1]" })
                    }
                }
            }, CancellationToken.None);

            // Must NOT fail or drop the MCP tool call even when UI subscriber throws!
            Assert.Null(actResp!["error"]);
            Assert.Equal(1, testLogger.ErrorCount);
            Assert.Contains("McpBridgeServer.OverlayIntentRaised", testLogger.LastErrorSummary);
        }
        finally
        {
            DiagnosticErrorLogger.Shared = prevShared;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void SlashCommandRouter_Parses_Logs_Command()
    {
        Assert.Equal(SlashCommandKind.OpenLogs, SlashCommandRouter.TryParse("/logs"));
        Assert.Equal(SlashCommandKind.OpenLogs, SlashCommandRouter.TryParse("/errors"));
    }
}
