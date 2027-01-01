using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class OverlayAndAutoAllowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-ov-auto-{Guid.NewGuid():N}");

    public OverlayAndAutoAllowTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    private sealed class StubBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var tname = @params?["name"]?.GetValue<string?>();
            if (method == "tools/call" && tname == "look")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[3] button \"Play\"" }),
                        ["structuredContent"] = new JsonObject
                        {
                            ["hwnd"] = 4242,
                            ["elements"] = new JsonArray(new JsonObject
                            {
                                ["index"] = 3,
                                ["role"] = "button",
                                ["name"] = "Play",
                                ["bounds"] = new JsonArray(100, 200, 80, 40)
                            })
                        }
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "{\"ok\":true}" })
                }
            });
        }
    }

    [Theory]
    [InlineData("red", "#F8FAFC", "#EF4444")]
    [InlineData("black", "#FFFFFF", "#F20A0A0C")]
    [InlineData("transparent", "#FFFFFF", "#00000000")]
    [InlineData("#ff3b30", "#FFFFFF", "#FF3B30")]
    [InlineData("38bdf8", "#FFFFFF", "#38BDF8")]
    [InlineData("not-a-color!!", "#F8FAFC", "#F8FAFC")]
    [InlineData(null, "#38BDF8", "#38BDF8")]
    public void OverlayColorParser_Handles_Named_Hex_And_Invalid_Fallbacks(string? input, string fallback, string expected)
    {
        Assert.Equal(expected, OverlayColorParser.ParseHex(input, fallback));
    }

    [Theory]
    [InlineData("small", 24.0)]
    [InlineData("large", 48.0)]
    [InlineData("giant", 80.0)]
    [InlineData("52px", 52.0)]
    [InlineData("500", 96.0)]
    [InlineData("4", 14.0)]
    public void OverlayFontSizeParser_Parses_Presets_And_Clamps_Numbers(string input, double expected)
    {
        Assert.Equal(expected, OverlayFontSizeParser.Parse(JsonValue.Create(input)));
    }

    [Fact]
    public void OverlayColorParser_Detects_Arabic_For_Rtl()
    {
        Assert.True(OverlayColorParser.ContainsArabic("هل تستمتع بالفيديو؟"));
        Assert.False(OverlayColorParser.ContainsArabic("Yes, I can hear you"));
    }

    [Theory]
    [InlineData("/auto", SlashCommandKind.ToggleAutoAllow)]
    [InlineData("/autoallow", SlashCommandKind.ToggleAutoAllow)]
    [InlineData("/allow-session", SlashCommandKind.ToggleAutoAllow)]
    public void SlashCommandRouter_Parses_AutoAllow_Commands(string input, SlashCommandKind expected)
    {
        Assert.Equal(expected, SlashCommandRouter.TryParse(input));
    }

    [Fact]
    public async Task ScreenWrite_And_ScreenClear_Emit_Styled_Commands_And_Redact_Text_In_Audit()
    {
        var audit = new AuditLogger(_tempDir);
        var policy = new SafetyPolicy();
        await using var bridge = new McpBridgeServer(new StubBackend(), policy, audit);

        ScreenWriteCommand? capturedWrite = null;
        ScreenClearCommand? capturedClear = null;
        bridge.ScreenWriteRequested += cmd => capturedWrite = cmd;
        bridge.ScreenClearRequested += cmd => capturedClear = cmd;

        var resp = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "screen_write",
                ["arguments"] = new JsonObject
                {
                    ["text"] = "Do you enjoy watching the video?",
                    ["text_color"] = "red",
                    ["bg_color"] = "black",
                    ["font_size"] = "large",
                    ["style"] = "pill",
                    ["position"] = "upper_center",
                    ["typewriter"] = true,
                    ["duration_ms"] = 8000
                }
            }
        }, CancellationToken.None);

        Assert.Null(resp!["error"]);
        Assert.NotNull(capturedWrite);
        Assert.Equal("Do you enjoy watching the video?", capturedWrite!.Text);
        Assert.Equal("#EF4444", capturedWrite.TextColor);
        Assert.Equal("#F20A0A0C", capturedWrite.BackgroundColor);
        Assert.Equal(48.0, capturedWrite.FontSize);
        Assert.Equal("pill", capturedWrite.Style);
        Assert.True(capturedWrite.Typewriter);
        Assert.Equal(8000, capturedWrite.DurationMs);

        // Audit log redacts the written text field
        var auditFile = Assert.Single(Directory.GetFiles(_tempDir, "audit-*.jsonl"));
        var auditText = File.ReadAllText(auditFile);
        Assert.DoesNotContain("Do you enjoy watching the video?", auditText);
        Assert.Contains("<redacted length=", auditText);

        var clearResp = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "screen_clear",
                ["arguments"] = new JsonObject { ["include_cursor"] = true }
            }
        }, CancellationToken.None);

        Assert.Null(clearResp!["error"]);
        Assert.NotNull(capturedClear);
        Assert.True(capturedClear!.IncludeCursor);
    }

    [Fact]
    public async Task PilotCursor_Moves_By_Coords_Or_Look_Target_And_Enforces_Sensitive_Scope()
    {
        var audit = new AuditLogger(_tempDir);
        var policy = new SafetyPolicy();
        var sensitive = new SensitiveSessionState();
        await using var bridge = new McpBridgeServer(new StubBackend(), policy, audit, sensitiveState: sensitive);

        PilotCursorCommand? captured = null;
        bridge.PilotCursorRequested += cmd => captured = cmd;

        // 1. Seed element bounds via look -> [3] at [100,200,80,40] -> center (140, 220)
        await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "look",
                ["arguments"] = new JsonObject { ["window"] = 4242, ["show"] = "elements" }
            }
        }, CancellationToken.None);

        // 2. Move cursor by semantic target "[3]"
        var respTarget = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "pilot_cursor",
                ["arguments"] = new JsonObject
                {
                    ["action"] = "point",
                    ["target"] = "[3]",
                    ["label"] = "Play button",
                    ["color"] = "gold"
                }
            }
        }, CancellationToken.None);

        Assert.Null(respTarget!["error"]);
        Assert.NotNull(captured);
        Assert.Equal("point", captured!.Action);
        Assert.Equal(140, captured.X);
        Assert.Equal(220, captured.Y);
        Assert.Equal("#EAB308", captured.Color);
        Assert.Equal("Play button", captured.Label);

        // 3. In Sensitive Session, pilot_cursor outside scope is rejected with -32010
        sensitive.Start(new SensitiveScope
        {
            Hwnd = 4242,
            ProcessName = "app",
            InitialWindowRect = new ScopeRect(0, 0, 800, 600),
            Rect = new ScopeRect(50, 50, 300, 300),
            AllowImages = false,
            RedactionOptions = new RedactionOptions(),
            SessionId = "s1"
        });

        var outOfScope = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "pilot_cursor",
                ["arguments"] = new JsonObject { ["action"] = "move", ["x"] = 900, ["y"] = 900 }
            }
        }, CancellationToken.None);
        Assert.Equal(-32010, outOfScope!["error"]!["code"]!.GetValue<int>());

        // Hide still works in Sensitive Session
        var hideResp = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 4,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "pilot_cursor",
                ["arguments"] = new JsonObject { ["action"] = "hide" }
            }
        }, CancellationToken.None);
        Assert.Null(hideResp!["error"]);
        Assert.Equal("hide", captured.Action);
    }

    [Fact]
    public async Task SessionAutoAllow_Skips_Prompts_Preserves_HardBlocks_And_Resets_On_EStop_Or_Sensitive()
    {
        var audit = new AuditLogger(_tempDir);
        var policy = new SafetyPolicy { AllowGuardedForeground = true };
        var sensitive = new SensitiveSessionState();
        await using var bridge = new McpBridgeServer(new StubBackend(), policy, audit, sensitiveState: sensitive);

        int promptCalls = 0;
        bridge.ConfirmWithLeaseAsync = (_, _, _) =>
        {
            promptCalls++;
            return Task.FromResult(ApprovalDecision.AllowSession);
        };

        // First confirmation-gated call prompts once; user selects AllowSession
        var r1 = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "window",
                ["arguments"] = new JsonObject { ["hwnd"] = 4242, ["action"] = "close" }
            }
        }, CancellationToken.None);
        Assert.Null(r1!["error"]);
        Assert.Equal(1, promptCalls);
        Assert.True(bridge.SessionAutoAllow);

        // Second & third confirmation-gated calls (irreversible act + unlisted launch) skip prompts completely
        var r2 = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 4242,
                    ["foreground"] = true,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "Send" })
                }
            }
        }, CancellationToken.None);
        Assert.Null(r2!["error"]);
        Assert.Equal(1, promptCalls);

        var r3 = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "launch",
                ["arguments"] = new JsonObject { ["app"] = "mycustomapp.exe" }
            }
        }, CancellationToken.None);
        Assert.Null(r3!["error"]);
        Assert.Equal(1, promptCalls);

        // Hard-blocks MUST remain blocked even while SessionAutoAllow is ON
        var blockedShell = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 4,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "launch",
                ["arguments"] = new JsonObject { ["app"] = "powershell.exe" }
            }
        }, CancellationToken.None);
        Assert.Equal(-32601, blockedShell!["error"]!["code"]!.GetValue<int>());

        var blockedTool = await bridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 5,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "clipboard",
                ["arguments"] = new JsonObject()
            }
        }, CancellationToken.None);
        Assert.Equal(-32601, blockedTool!["error"]!["code"]!.GetValue<int>());

        // Emergency Stop (RevokeLeases) MUST disable SessionAutoAllow
        bridge.RevokeLeases();
        Assert.False(bridge.SessionAutoAllow);

        // Sensitive Session MUST block enabling SessionAutoAllow
        sensitive.Start(new SensitiveScope
        {
            Hwnd = 4242,
            ProcessName = "app",
            InitialWindowRect = new ScopeRect(0, 0, 800, 600),
            Rect = new ScopeRect(50, 50, 300, 300),
            AllowImages = false,
            RedactionOptions = new RedactionOptions(),
            SessionId = "s2"
        });
        Assert.False(bridge.SetSessionAutoAllow(true));
        Assert.False(bridge.SessionAutoAllow);
    }

    [Fact]
    public void OverlayCoordinateMath_Handles_NegativeOrigin_MixedDpi_And_OriginShift()
    {
        // Primary monitor (0,0,1920,1080) @ 150% DPI (windowScale = 1/1.5),
        // Secondary monitor left of primary (-1920,0,1920,1080) @ 100% DPI.
        // Spanning window physical origin is (-1920, 0).
        double scale150 = 1.0 / 1.5;

        // Point on left monitor at physical (-960, 540) -> delta from origin is (+960, +540)
        var leftPt = OverlayCoordinateMath.PhysicalPointToOverlayDip(-960, 540, -1920, 0, scale150, scale150);
        Assert.Equal(640.0, leftPt.X, precision: 4);
        Assert.Equal(360.0, leftPt.Y, precision: 4);

        // Point on primary monitor at physical (960, 540) -> delta from origin is (+2880, +540)
        var primaryPt = OverlayCoordinateMath.PhysicalPointToOverlayDip(960, 540, -1920, 0, scale150, scale150);
        Assert.Equal(1920.0, primaryPt.X, precision: 4);
        Assert.Equal(360.0, primaryPt.Y, precision: 4);

        // Vertical negative monitor above primary: physical origin (0, -1080) @ 125% DPI (0.8)
        var topRect = OverlayCoordinateMath.PhysicalRectToOverlayDip(100, -980, 400, 300, 0, -1080, 0.8, 0.8, minWidth: 32, minHeight: 28);
        Assert.Equal(80.0, topRect.X, precision: 4);
        Assert.Equal(80.0, topRect.Y, precision: 4);
        Assert.Equal(320.0, topRect.Width, precision: 4);
        Assert.Equal(240.0, topRect.Height, precision: 4);

        // After left monitor disconnects, virtual origin shifts from -1920 back to 0:
        // Same physical primary point (960, 540) re-projects cleanly to (640, 360)
        var shiftedPt = OverlayCoordinateMath.PhysicalPointToOverlayDip(960, 540, 0, 0, scale150, scale150);
        Assert.Equal(640.0, shiftedPt.X, precision: 4);
        Assert.Equal(360.0, shiftedPt.Y, precision: 4);

        // Clamping keeps banners inside canvas bounds
        var clamped = OverlayCoordinateMath.ClampToCanvas(-50, 2000, 300, 100, canvasWidth: 1280, canvasHeight: 720, margin: 12);
        Assert.Equal(12.0, clamped.X, precision: 4);
        Assert.Equal(608.0, clamped.Y, precision: 4);
    }

    [Fact]
    public void OverlayCoordinateMath_Does_Not_Overflow_Int32_With_Extreme_Coords_And_Negative_Origin()
    {
        // int.MaxValue - (-1920) would overflow Int32 to a negative number if subtracted as int before double conversion.
        var pt = OverlayCoordinateMath.PhysicalPointToOverlayDip(int.MaxValue, int.MaxValue, -1920, -1080, 1.0, 1.0);
        Assert.True(pt.X > int.MaxValue);
        Assert.True(pt.Y > int.MaxValue);

        var clamped = OverlayCoordinateMath.ClampToCanvas(pt.X, pt.Y, 20, 20, canvasWidth: 3840, canvasHeight: 1080, margin: 4);
        Assert.Equal(3816.0, clamped.X, precision: 4);
        Assert.Equal(1056.0, clamped.Y, precision: 4);

        var rect = OverlayCoordinateMath.PhysicalRectToOverlayDip(int.MaxValue, int.MinValue, 100, 50, -1920, 1080, 0.5, 0.5);
        Assert.True(rect.X > 0);
        Assert.True(rect.Y < 0);
    }

    [Fact]
    public void PillWindowPlacement_Keeps_Expanded_Modal_On_Secondary_Monitor_And_Resets_To_Primary_TopRight_On_Disconnect()
    {
        var primary = new OverlayDipRect(0, 0, 1920, 1040);
        var rightSecondary = new OverlayDipRect(1920, 0, 1920, 1040);
        var leftSecondary = new OverlayDipRect(-1920, 0, 1920, 1040);

        // 1. Pill moved to right secondary monitor, then expanded to 500x460 modal -> stays on right secondary monitor!
        var expandedRight = PillWindowPlacement.ResolveClampedPosition(
            left: 3600, top: 40, width: 500, height: 460,
            monitorWorkAreas: [primary, rightSecondary],
            primaryWorkArea: primary);
        Assert.True(expandedRight.X >= rightSecondary.X + 8);
        Assert.True(expandedRight.X + 500 <= rightSecondary.Right - 8);
        Assert.Equal(40, expandedRight.Y, precision: 4);

        // 2. Pill moved to left secondary monitor (negative X), then expanded -> stays on left secondary monitor!
        var expandedLeft = PillWindowPlacement.ResolveClampedPosition(
            left: -200, top: 50, width: 500, height: 460,
            monitorWorkAreas: [leftSecondary, primary],
            primaryWorkArea: primary);
        Assert.True(expandedLeft.X >= leftSecondary.X + 8);
        Assert.True(expandedLeft.X + 500 <= leftSecondary.Right - 8);
        Assert.Equal(50, expandedLeft.Y, precision: 4);

        // 3. Secondary monitor disconnected (only primary remains) while Pill was on old secondary monitor ->
        //    resets cleanly to TOP-RIGHT of primary monitor (not bottom)!
        var afterDisconnect = PillWindowPlacement.ResolveClampedPosition(
            left: 3600, top: 800, width: 72, height: 72,
            monitorWorkAreas: [primary],
            primaryWorkArea: primary,
            resetOffscreenToTopRight: true);
        Assert.Equal(1920 - 72 - 12, afterDisconnect.X, precision: 4);
        Assert.Equal(20, afterDisconnect.Y, precision: 4);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
