using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class UxBatchingOverlayQuotaTests
{
    private sealed class HandOffFakeBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = "I can't do this without the mouse: can you leave me the PC for 10 seconds? Say yes, then don't touch anything."
                    })
                }
            });
        }
    }

    [Fact]
    public void BrowserFastPathParser_Stops_At_Comma_And_Opens_Bare_Domain_Directly()
    {
        var prompt = "Open a new tab in Brave, search for chess.com, and go play a bot with a rating of more than 1,000 and try to win";
        Assert.True(BrowserFastPathParser.TryParse(prompt, out var intent));
        Assert.Equal("brave", intent!.BrowserApp);
        Assert.Equal("https://chess.com", intent.Url);
        Assert.Null(intent.SearchQuery);

        // Comma-delimited non-domain search must stop cleanly before the comma
        var prompt2 = "Open Brave, search for weather Cairo, and tell me the temperature";
        Assert.True(BrowserFastPathParser.TryParse(prompt2, out var intent2));
        Assert.Equal("weather Cairo", intent2!.SearchQuery);
        Assert.DoesNotContain("temperature", intent2.Url);
    }

    [Fact]
    public async Task McpBridge_ScreenWrite_Normalizes_Space_Positions_And_AutoHides_By_Default()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-sw-{Guid.NewGuid():N}");
        await using var server = new McpBridgeServer(new HandOffFakeBackend(), new SafetyPolicy(), new AuditLogger(tempDir));

        var cmds = new List<ScreenWriteCommand>();
        server.ScreenWriteRequested += c => cmds.Add(c);

        // "top left" (with space!) must normalize to "top_left" and default to 18000ms auto-hide for card
        var resp1 = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "screen_write",
                ["arguments"] = new JsonObject
                {
                    ["text"] = "Move 11. c3 prepares d4.",
                    ["title"] = "Chess Move Explanation",
                    ["bg_color"] = "black",
                    ["text_color"] = "white",
                    ["position"] = "top left"
                }
            }
        }, CancellationToken.None);

        Assert.Null(resp1!["error"]);
        Assert.Single(cmds);
        Assert.Equal("top_left", cmds[0].Position);
        Assert.Equal("card", cmds[0].Style);
        Assert.Equal(18000, cmds[0].DurationMs);

        // Explicit persist=true keeps durationMs=0
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "screen_write",
                ["arguments"] = new JsonObject
                {
                    ["text"] = "Pinned banner",
                    ["position"] = "bottom right",
                    ["persist"] = true
                }
            }
        }, CancellationToken.None);

        Assert.Equal(2, cmds.Count);
        Assert.Equal("bottom_right", cmds[1].Position);
        Assert.Equal(0, cmds[1].DurationMs);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_Annotates_HandOff_Ask_To_Use_Foreground_True_Instead_Of_Chat_Question()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-ho-{Guid.NewGuid():N}");
        await using var server = new McpBridgeServer(new HandOffFakeBackend(), new SafetyPolicy(), new AuditLogger(tempDir));

        var resp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 123,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[1]" })
                }
            }
        }, CancellationToken.None);

        var text = resp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("BRIDGE_NOTE: Retry this call immediately with foreground=true", text);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public void VoiceTranscriptGuard_Rejects_MixedScript_Hallucination_And_Allows_Bilingual_Arabic_English()
    {
        Assert.True(VoiceTranscriptGuard.IsLikelyHallucination("أ zeigt أيض؟ كتاب ١٩ أحد لا تدلس لخس بقايا اتبع الغربة Personality وز와 سعر كشش اتخذ أيضا些 هادstore"));
        Assert.True(VoiceTranscriptGuard.IsLikelyHallucination("   ...  "));

        Assert.False(VoiceTranscriptGuard.IsLikelyHallucination("Open Brave and play 2048"));
        Assert.False(VoiceTranscriptGuard.IsLikelyHallucination("افتح Brave وابحث عن chess.com"));
        Assert.False(VoiceTranscriptGuard.IsLikelyHallucination("كمل لعب الشطرنج لحد ما تكسب"));
    }

    [Fact]
    public void OperationalRules_Includes_General_Batching_Continuous_Play_And_Paywall_Recovery()
    {
        Assert.Contains("GENERAL MULTI-STEP BATCHING", AcpSessionClient.OperationalRules);
        Assert.Contains("CONTINUOUS EXECUTION", AcpSessionClient.OperationalRules);
        Assert.Contains("paywall / free-trial", AcpSessionClient.OperationalRules);
        Assert.Contains("NEVER repeat Nexus's 'Say yes...'", AcpSessionClient.OperationalRules);
    }
}
