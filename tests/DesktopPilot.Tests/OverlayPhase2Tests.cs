using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class OverlayPhase2Tests
{
    private sealed class FakeLookActBackend : IMcpBackend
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
                            ["hwnd"] = 808,
                            ["frame"] = new JsonArray(0, 0, 1280, 720),
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 1, ["role"] = "Edit", ["name"] = "Search Box", ["bounds"] = new JsonArray(200, 120, 320, 36) },
                                new JsonObject { ["index"] = 2, ["role"] = "Button", ["name"] = "Search", ["bounds"] = new JsonArray(540, 120, 90, 36) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "look ok" })
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "act ok" })
                }
            });
        }
    }

    [Fact]
    public void CursorMorphResolver_Maps_ControlTypes_To_Expected_Shapes()
    {
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.FromControlType("Edit"));
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.FromControlType("ControlType.Document"));
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.FromControlType("ComboBox"));

        Assert.Equal(CursorShape.Hand, CursorMorphResolver.FromControlType("Button"));
        Assert.Equal(CursorShape.Hand, CursorMorphResolver.FromControlType("Hyperlink"));
        Assert.Equal(CursorShape.Hand, CursorMorphResolver.FromControlType("MenuItem"));

        Assert.Equal(CursorShape.Eye, CursorMorphResolver.FromControlType("Button", isVisionActive: true));
        Assert.Equal(CursorShape.Arrow, CursorMorphResolver.FromControlType("Pane"));
        Assert.Equal(CursorShape.Arrow, CursorMorphResolver.FromControlType(null));

        // State/verb-driven morphing (Thinking, Typing, Clicking, Vision, Normal)
        Assert.Equal(CursorShape.Thinking, CursorMorphResolver.Resolve(null, null, CursorMood.Thinking));
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.Resolve(null, "type", CursorMood.Acting));
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.Resolve(null, "key", CursorMood.Acting));
        Assert.Equal(CursorShape.Hand, CursorMorphResolver.Resolve(null, "click", CursorMood.Acting));
        Assert.Equal(CursorShape.Eye, CursorMorphResolver.Resolve("Edit", "type", CursorMood.Vision));
        Assert.Equal(CursorShape.Arrow, CursorMorphResolver.Resolve(null, "open", CursorMood.Acting));
    }

    [Fact]
    public void PilotOverlayTheme_Uses_Antigravity_Brand_Palette()
    {
        Assert.Equal("#38BDF8", PilotOverlayTheme.AccentHex(CursorMood.Acting));
        Assert.Equal("#818CF8", PilotOverlayTheme.AccentHex(CursorMood.Thinking));
        Assert.Equal("#22D3EE", PilotOverlayTheme.AccentHex(CursorMood.Vision));
        Assert.Equal("#F59E0B", PilotOverlayTheme.AccentHex(CursorMood.Confirm));
        Assert.Equal("#10B981", PilotOverlayTheme.AccentHex(CursorMood.Done));
        Assert.Equal("#F43F5E", PilotOverlayTheme.AccentHex(CursorMood.Error));
        Assert.Equal("#A855F7", PilotOverlayTheme.AccentHex(CursorMood.Sensitive));
    }

    [Fact]
    public void CursorArcFlight_Computes_Smooth_Curved_Path_And_Adaptive_Duration()
    {
        var flight = new CursorArcFlight(new CursorPoint(100, 300), new CursorPoint(600, 300));
        Assert.InRange(flight.DurationMs, CursorArcFlight.MinDurationMs, CursorArcFlight.MaxDurationMs);

        var p0 = flight.Sample(0.0);
        var pMid = flight.Sample(0.5);
        var p1 = flight.Sample(1.0);

        Assert.Equal(100, p0.X, 1);
        Assert.Equal(300, p0.Y, 1);
        Assert.Equal(600, p1.X, 1);
        Assert.Equal(300, p1.Y, 1);
        // Horizontal flight should bow upward (Y < 300)
        Assert.True(pMid.Y < 295.0, $"Expected upward arc curvature, got Y={pMid.Y}");
    }

    [Fact]
    public void CursorTrailBuffer_Caps_At_14_Points_FIFO()
    {
        var trail = new CursorTrailBuffer();
        for (int i = 0; i < 25; i++)
            trail.Add(new CursorPoint(i * 10, i * 5));

        Assert.Equal(CursorTrailBuffer.DefaultMaxPoints, trail.Count);
        var snap = trail.Snapshot();
        Assert.Equal(110, snap[0].X);
        Assert.Equal(240, snap[^1].X);
    }

    [Fact]
    public void DoubleEscDetector_Triggers_Within_Window_And_Ignores_Synthetic_Esc()
    {
        var detector = new DoubleEscDetector();
        var t0 = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        // Single press does not trigger
        Assert.False(detector.RecordEscPress(t0));
        // Second press after 1200ms (> 1000ms window) does not trigger, resets window
        Assert.False(detector.RecordEscPress(t0.AddMilliseconds(1200)));
        // Third press 400ms later triggers!
        Assert.True(detector.RecordEscPress(t0.AddMilliseconds(1600)));

        // Synthetic Esc sent by Pilot must be ignored
        detector.MarkSyntheticEscSent(t0.AddSeconds(5), suppressMs: 300);
        Assert.False(detector.RecordEscPress(t0.AddSeconds(5).AddMilliseconds(50)));
        Assert.False(detector.RecordEscPress(t0.AddSeconds(5).AddMilliseconds(150)));
    }

    [Fact]
    public async Task McpBridge_Emits_Enriched_OverlayIntent_With_StepNumber_ControlType_And_LiveTypedText()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-p2-{Guid.NewGuid():N}");
        await using var server = new McpBridgeServer(new FakeLookActBackend(), new SafetyPolicy(), new AuditLogger(tempDir));

        var intents = new List<OverlayIntent>();
        server.OverlayIntentRaised += i => intents.Add(i);

        // 1. Look populates metadata (Edit "Search Box", Button "Search")
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 808 } }
        }, CancellationToken.None);

        // 2. Type into Edit [1] -> Step 1, ControlType="Edit" (IBeam), Verb="type", LiveTypedText="Antigravity"
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 808,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "typeText", ["target"] = "[1]", ["text"] = "Antigravity" })
                }
            }
        }, CancellationToken.None);

        Assert.Single(intents);
        Assert.Equal(1, intents[0].StepNumber);
        Assert.Equal("Edit", intents[0].ControlType);
        Assert.Equal(CursorShape.IBeam, CursorMorphResolver.FromControlType(intents[0].ControlType));
        Assert.Equal("type", intents[0].Verb);
        Assert.Equal("Antigravity", intents[0].LiveTypedText);
        Assert.Equal(CursorMood.Acting, intents[0].Mood);

        // 3. Re-look and click Button [2] -> Step 2, ControlType="Button" (Hand)
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 808 } }
        }, CancellationToken.None);

        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 4,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 808,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[2]" })
                }
            }
        }, CancellationToken.None);

        Assert.Equal(2, intents.Count);
        Assert.Equal(2, intents[1].StepNumber);
        Assert.Equal("Button", intents[1].ControlType);
        Assert.Equal(CursorShape.Hand, CursorMorphResolver.FromControlType(intents[1].ControlType));
        Assert.Equal("click", intents[1].Verb);

        // 4. ResetTurnState resets step counter
        server.ResetTurnState();
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 5,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 808 } }
        }, CancellationToken.None);
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 6,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 808,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[2]" })
                }
            }
        }, CancellationToken.None);

        Assert.Equal(1, intents[2].StepNumber);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
}
