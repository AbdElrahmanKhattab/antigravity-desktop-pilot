using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class ClickAccuracyAndLiveSpeechTests
{
    [Fact]
    public void ResolvePointToScreen_Never_DoubleAdds_Origin_On_NonMaximized_Window()
    {
        var nonMaxWin = (X: 200, Y: 100, W: 1000, H: 800);

        // Already screen-absolute point inside [200..1200, 100..900] -> MUST NOT shift to (950, 600)!
        Assert.Equal((750, 500), McpBridgeServer.ResolvePointToScreen(750, 500, nonMaxWin));

        // Window-relative point (50, 40) outside window rect -> shifts cleanly by +(200, 100) to (250, 140)
        Assert.Equal((250, 140), McpBridgeServer.ResolvePointToScreen(50, 40, nonMaxWin));

        // Maximized window (-8, -8, 1936, 1048) -> origin clamped to 0,0 -> exact pass-through
        var maxWin = (X: -8, Y: -8, W: 1936, H: 1048);
        Assert.Equal((749, 819), McpBridgeServer.ResolvePointToScreen(749, 819, maxWin));
    }

    [Fact]
    public void BuildExactRectsSummary_Emits_Exact_Board_And_Prominent_Button_Rects_Without_Root_Cover()
    {
        var sc = new JsonObject
        {
            ["frame"] = new JsonArray(0, 0, 1920, 1032),
            ["elements"] = new JsonArray(
                new JsonObject { ["index"] = 1, ["role"] = "window", ["name"] = "Brave", ["bounds"] = new JsonArray(-8, -8, 1936, 1048) },
                new JsonObject { ["index"] = 2, ["role"] = "pane", ["name"] = "FullCover", ["bounds"] = new JsonArray(0, 0, 1920, 1032) },
                new JsonObject { ["index"] = 180, ["role"] = "group", ["name"] = "", ["bounds"] = new JsonArray(406, 182, 783, 781) },
                new JsonObject { ["index"] = 288, ["role"] = "button", ["name"] = "Play", ["bounds"] = new JsonArray(1234, 936, 475, 62) }
            )
        };

        var summary = McpBridgeServer.BuildExactRectsSummary(sc);
        Assert.Contains("[EXACT_RECTS]", summary);
        Assert.Contains("[180] group rect=[406,182,783,781] center=797,572", summary);
        Assert.Contains("[288] button \"Play\" rect=[1234,936,475,62] center=1471,967", summary);
        Assert.DoesNotContain("FullCover", summary);
    }

    [Fact]
    public async Task SpeakTool_Is_Listed_Enqueues_Live_Speech_And_Respects_Safety_And_Sensitive_Audit()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-speak-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var policy = new SafetyPolicy();
            var sensitive = new SensitiveSessionState();
            var audit = new AuditLogger(tempDir);
            await using var bridge = new McpBridgeServer(new StubBackend(), policy, audit, sensitiveState: sensitive);

            var spoken = new List<(string Text, bool Interrupt)>();
            bridge.SpeakRequested += (txt, intr) => spoken.Add((txt, intr));

            // 1. tools/list exposes speak
            var listResp = await bridge.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/list"
            }, CancellationToken.None);
            var tools = listResp!["result"]!["tools"]!.AsArray();
            Assert.Contains(tools, t => t?["name"]?.GetValue<string>() == "speak");

            // 2. Valid speak call triggers live SpeakRequested immediately
            var okResp = await bridge.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "speak",
                    ["arguments"] = new JsonObject
                    {
                        ["text"] = "حركت البيدق لـ e4 عشان أسيطر على الوسط.",
                        ["interrupt"] = true
                    }
                }
            }, CancellationToken.None);
            Assert.Null(okResp!["error"]);
            Assert.Single(spoken);
            Assert.Equal("حركت البيدق لـ e4 عشان أسيطر على الوسط.", spoken[0].Text);
            Assert.True(spoken[0].Interrupt);

            // 3. Empty speak text is blocked by SafetyPolicy
            var badResp = await bridge.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "speak",
                    ["arguments"] = new JsonObject { ["text"] = "   " }
                }
            }, CancellationToken.None);
            Assert.NotNull(badResp!["error"]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task MouseBurst_Reports_ScreenChanged_And_Passes_LastClickedPoints_To_VisionAnnotator()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-burst-vis-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var policy = new SafetyPolicy { AllowForeground = true, AllowImages = true };
            var injector = new FakeMouseInjector();
            await using var bridge = new McpBridgeServer(new StubBackend(), policy, new AuditLogger(tempDir), mouseBurstInjector: injector);

            int frameCall = 0;
            bridge.FrameThumbnailCapturer = _ =>
            {
                frameCall++;
                var arr = new byte[FrameStuckDetector.FrameLength];
                Array.Fill(arr, frameCall == 1 ? (byte)10 : (byte)200); // visual change!
                return arr;
            };

            IReadOnlyList<(int X, int Y)>? observedClicks = null;
            bridge.VisionImageAnnotatorWithContext = (bytes, mime, ox, oy, clicks) =>
            {
                observedClicks = clicks;
                return (bytes, mime, 1920, 1032);
            };

            var resp = await bridge.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 10,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 999,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["pace_ms"] = 80,
                        ["then"] = "both",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "749,819" },
                            new JsonObject { ["kind"] = "click", ["target"] = "749,622" })
                    }
                }
            }, CancellationToken.None);

            var text = resp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("\"screenChanged\":true", text);
            Assert.Contains("CLICK(x,y)", text);
            Assert.NotNull(observedClicks);
            Assert.Equal(2, observedClicks!.Count);
            Assert.Equal((749, 819), observedClicks[0]);
            Assert.Equal((749, 622), observedClicks[1]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void PromptRequestsLiveSpeech_And_CompactHud_PassThrough_Guard()
    {
        Assert.True(AcpSessionClient.PromptRequestsLiveSpeech("العب شطرنج وقولي وأنت بتلعب ليه حركت الحركة دي"));
        Assert.True(AcpSessionClient.PromptRequestsLiveSpeech("Play chess and tell me why you made each move"));
        Assert.False(AcpSessionClient.PromptRequestsLiveSpeech("Open calculator and compute 5 + 5"));

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var hudCs = File.ReadAllText(Path.Combine(repoRoot, "src", "DesktopPilot.App", "UI", "HudWindow.xaml.cs"));
        Assert.Contains("WS_EX_TRANSPARENT", hudCs);
        Assert.Contains("WDA_EXCLUDEFROMCAPTURE", hudCs);
    }

    private sealed class FakeMouseInjector : IMouseBurstInjector
    {
        public Task<MouseBurstResult> SendBurstAsync(
            long targetHwnd,
            IReadOnlyList<MouseBurstStep> steps,
            int paceMs,
            Func<bool> isStopped,
            Action<MouseBurstPulse>? onStepExecuted = null,
            CancellationToken ct = default) =>
            Task.FromResult(new MouseBurstResult(steps.Count, null, false, false));
    }

    private sealed class StubBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            if (method == "tools/list")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray(
                            new JsonObject { ["name"] = "look", ["inputSchema"] = new JsonObject() },
                            new JsonObject { ["name"] = "act", ["inputSchema"] = new JsonObject() })
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = "look ok" },
                        new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String([1, 2, 3, 4]) })
                }
            });
        }
    }
}
