using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Settings;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class QuotaAndShapesTests
{
    private sealed class DummyBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" }) }
            });
    }

    [Fact]
    public void UserPreferences_Defaults_UseMinimalCustomAgent_Off_To_Prevent_Quota_Multiplier_Bug()
    {
        var prefs = new UserPreferences();
        Assert.False(prefs.UseMinimalCustomAgent);
    }

    [Fact]
    public void OverlayShapeParser_Maps_Box_Rectangle_Square_Circle_Oval_And_Card()
    {
        Assert.Equal("rectangle", OverlayShapeParser.Parse("box", "hi", null));
        Assert.Equal("rectangle", OverlayShapeParser.Parse("rectangle", "hi", null));
        Assert.Equal("square", OverlayShapeParser.Parse("square", "hi", null));
        Assert.Equal("circle", OverlayShapeParser.Parse("circle", "hi", null));
        Assert.Equal("pill", OverlayShapeParser.Parse("oval", "hi", null));
        Assert.Equal("card", OverlayShapeParser.Parse("card", "hi", null));
    }

    [Fact]
    public void OverlayColorParser_ContrastGuard_Prevents_BlackOnBlack_And_WhiteOnWhite()
    {
        // Unreadable black on dark -> auto-flipped to light
        Assert.Equal("#F8FAFC", OverlayColorParser.EnsureReadableContrast("#000000", "#F20A0A0C"));
        // Unreadable white on white -> auto-flipped to dark
        Assert.Equal("#0A0A0C", OverlayColorParser.EnsureReadableContrast("#FFFFFF", "#FFFFFF"));
        // Readable black on white -> preserved
        Assert.Equal("#0A0A0C", OverlayColorParser.EnsureReadableContrast("#0A0A0C", "#FFFFFF"));
        // Readable white on black -> preserved
        Assert.Equal("#FFFFFF", OverlayColorParser.EnsureReadableContrast("#FFFFFF", "#0A0A0C"));
    }

    [Fact]
    public async Task McpBridge_ScreenWrite_Accepts_Color_Aliases_Shapes_And_Enforces_Contrast()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-shapes-{Guid.NewGuid():N}");
        await using var server = new McpBridgeServer(new DummyBackend(), new SafetyPolicy(), new AuditLogger(tempDir));

        var cmds = new List<ScreenWriteCommand>();
        server.ScreenWriteRequested += c => cmds.Add(c);

        // White background via camelCase backgroundColor + black text + square shape + top left
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "screen_write",
                ["arguments"] = new JsonObject
                {
                    ["text"] = "15. Qg7# checkmate!",
                    ["backgroundColor"] = "white",
                    ["textColor"] = "black",
                    ["shape"] = "square",
                    ["position"] = "top left"
                }
            }
        }, CancellationToken.None);

        Assert.Single(cmds);
        Assert.Equal("#F8FAFC", cmds[0].BackgroundColor);
        Assert.Equal("#F20A0A0C", cmds[0].TextColor);
        Assert.Equal("square", cmds[0].Style);
        Assert.Equal("top_left", cmds[0].Position);

        // Missing bg_color (defaults dark) + black text -> ContrastGuard auto-flips text to #F8FAFC!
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
                    ["text"] = "Must stay readable",
                    ["text_color"] = "#000000",
                    ["style"] = "circle"
                }
            }
        }, CancellationToken.None);

        Assert.Equal(2, cmds.Count);
        Assert.Equal("circle", cmds[1].Style);
        Assert.Equal("#F8FAFC", cmds[1].TextColor);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
}
