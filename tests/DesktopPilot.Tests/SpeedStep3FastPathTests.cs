using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class SpeedStep3FastPathTests
{
    private sealed class FakeStep3Backend : IMcpBackend
    {
        public int WindowsCallCount { get; private set; }
        public int WindowFrontCallCount { get; private set; }

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var tool = @params?["name"]?.GetValue<string?>() ?? "";
            if (tool == "launch")
            {
                // Simulate already-running Brave where Nexus launch returns no hwnd
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Launched tab in existing Brave." })
                    }
                });
            }

            if (tool == "windows")
            {
                WindowsCallCount++;
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["windows"] = new JsonArray(
                                new JsonObject { ["hwnd"] = 424242, ["title"] = "2048 game - Google Search - Brave", ["process"] = "brave.exe" })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "brave window" })
                    }
                });
            }

            if (tool == "window")
            {
                WindowFrontCallCount++;
            }

            if (tool == "look")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject { ["hwnd"] = 424242, ["elements"] = new JsonArray() },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Score 128 | Game over" })
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" }) }
            });
        }
    }

    private sealed class CountingBurstInjector : IKeyBurstInjector
    {
        public int TotalKeysSent { get; private set; }

        public Task<KeyBurstResult> SendBurstAsync(
            long targetHwnd,
            IReadOnlyList<string> keys,
            int delayMs,
            Func<bool> isStopped,
            CancellationToken ct = default)
        {
            TotalKeysSent += keys.Count;
            return Task.FromResult(new KeyBurstResult(keys.Count, false, false));
        }
    }

    [Fact]
    public void BrowserFastPathParser_Parses_English_Arabic_DirectUrl_And_Rejects_Unsafe()
    {
        Assert.True(BrowserFastPathParser.TryParse("Open Brave browser and search for the 2048 game and play it", out var en));
        Assert.Equal("brave", en!.BrowserApp);
        Assert.Equal("2048 game", en.SearchQuery);
        Assert.Equal("https://www.google.com/search?q=2048%20game", en.Url);

        Assert.True(BrowserFastPathParser.TryParse("افتح Brave وابحث عن 2048 والعب", out var ar));
        Assert.Equal("brave", ar!.BrowserApp);
        Assert.Equal("2048", ar.SearchQuery);

        Assert.True(BrowserFastPathParser.TryParse("Open https://2048game.com in Edge", out var direct));
        Assert.Equal("msedge", direct!.BrowserApp);
        Assert.Equal("https://2048game.com", direct.Url);
        Assert.Null(direct.SearchQuery);

        // Unsafe URI or non-browser prompts must NOT match
        Assert.False(BrowserFastPathParser.TryParse("Open javascript:alert(1) in Brave", out _));
        Assert.False(BrowserFastPathParser.TryParse("Open Notepad and type hello", out _));
        Assert.False(BrowserFastPathParser.TryParse("/help", out _));
    }

    [Fact]
    public async Task McpBridge_Launch_Resolves_Existing_Browser_Hwnd_Locally_Without_Extra_WindowFront_Rpc()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-s3-launch-{Guid.NewGuid():N}");
        var backend = new FakeStep3Backend();
        long activatedHwnd = 0;

        await using var server = new McpBridgeServer(backend, new SafetyPolicy(), new AuditLogger(tempDir))
        {
            BringLaunchedAppsToFront = true,
            LaunchedWindowActivated = h => activatedHwnd = h
        };

        var resp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "launch",
                ["arguments"] = new JsonObject
                {
                    ["app"] = "brave",
                    ["args"] = "https://www.google.com/search?q=2048+game"
                }
            }
        }, CancellationToken.None);

        Assert.Null(resp!["error"]);
        var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("[RESOLVED_WINDOW hwnd=424242", text);
        Assert.Equal(424242, activatedHwnd);
        Assert.Equal(1, backend.WindowsCallCount);
        Assert.Equal(0, backend.WindowFrontCallCount); // local Win32 activation skipped extra Nexus RPC!

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_KeyBurst_Stops_Early_On_Stall_And_Flags_StopOnText()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-s3-stall-{Guid.NewGuid():N}");
        var backend = new FakeStep3Backend();
        var injector = new CountingBurstInjector();
        await using var server = new McpBridgeServer(backend, new SafetyPolicy { AllowGuardedForeground = true }, new AuditLogger(tempDir), keyBurstInjector: injector);
        server.ConfirmIrreversibleAsync = (_, _) => Task.FromResult(true);

        // Return identical 16x16 frame every time -> simulates stalled/boxed-in 2048 board
        var staticFrame = new byte[FrameStuckDetector.FrameLength];
        Array.Fill(staticFrame, (byte)77);
        server.FrameThumbnailCapturer = _ => staticFrame;

        var keys = new JsonArray("down", "left", "down", "left", "down", "left", "down", "left", "down", "left", "down", "left");
        var resp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "key_burst",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 424242,
                    ["keys"] = keys,
                    ["stop_on_stall"] = true,
                    ["stop_on_text"] = "Game over",
                    ["observe_after"] = true
                }
            }
        }, CancellationToken.None);

        Assert.Null(resp!["error"]);
        var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("stoppedBy=stall", text);
        Assert.Contains("matchedStopText=\"Game over\"", text);
        Assert.Contains("[UIA_AFTER]", text);
        Assert.Equal(4, injector.TotalKeysSent); // stopped after 2 unchanged chunks (4/12 keys) instead of blindly sending all 12!

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
}
