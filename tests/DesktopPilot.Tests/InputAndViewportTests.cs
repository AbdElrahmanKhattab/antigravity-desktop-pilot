using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class InputAndViewportTests
{
    private sealed class Phase1FakeBackend : IMcpBackend
    {
        public int ActForwardCount { get; private set; }
        public Func<string, JsonNode?, JsonObject>? OnForward { get; set; }

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var toolName = @params?["name"]?.GetValue<string?>() ?? "";
            if (toolName == "act") ActForwardCount++;
            if (OnForward is not null)
            {
                var custom = OnForward(toolName, @params);
                custom["id"] = clientIdNode?.DeepClone();
                return Task.FromResult(custom);
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "" })
                }
            });
        }
    }

    private sealed class FakeKeyBurstInjector : IKeyBurstInjector
    {
        public int Calls { get; private set; }

        public Task<KeyBurstResult> SendBurstAsync(
            long targetHwnd,
            IReadOnlyList<string> keys,
            int delayMs,
            Func<bool> isStopped,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new KeyBurstResult(keys.Count, false, false));
        }
    }

    [Fact]
    public void ViewportGuard_Excludes_BookmarksBar_Above_DocumentControl()
    {
        var windowRect = PixelRect.FromBounds(0, 0, 1280, 720);
        var documentRect = PixelRect.FromBounds(0, 110, 1280, 610);
        var viewport = ViewportGuard.Intersect(windowRect, documentRect);

        var bookmarkBarElement = PixelRect.FromBounds(120, 78, 140, 26);
        var pageLink = PixelRect.FromBounds(120, 160, 220, 32);

        Assert.Equal(110, viewport.Top);
        Assert.False(ViewportGuard.IsElementVisibleInViewport(bookmarkBarElement, viewport));
        Assert.True(ViewportGuard.IsElementVisibleInViewport(pageLink, viewport));
    }

    [Fact]
    public void ViewportGuard_OcclusionMatch_Rejects_Mismatched_Element()
    {
        Assert.True(ViewportGuard.IsOcclusionMatch("Search Google", "Hyperlink", "Search Google", "Hyperlink"));
        Assert.False(ViewportGuard.IsOcclusionMatch("First Result", "Hyperlink", "My Bookmark", "Button"));
    }

    [Fact]
    public void KeyBurstKeyMap_Marks_Arrows_And_Nav_As_Extended_And_HoldTime_In_Range()
    {
        Assert.InRange(KeyBurstKeyMap.RecommendedHoldMs, 30, 50);

        foreach (var extKey in new[] { "up", "down", "left", "right", "home", "end", "pageup", "pagedown" })
        {
            Assert.True(KeyBurstKeyMap.TryResolve(extKey, out var d));
            Assert.True(d.IsExtended, $"Expected '{extKey}' to be an extended key.");
        }

        foreach (var stdKey in new[] { "w", "a", "s", "d", "space", "tab" })
        {
            Assert.True(KeyBurstKeyMap.TryResolve(stdKey, out var d));
            Assert.False(d.IsExtended, $"Expected '{stdKey}' to be a non-extended key.");
        }

        Assert.False(KeyBurstKeyMap.TryResolve("alt+f4", out _));
    }

    [Fact]
    public void FrameStuckDetector_Flags_Stuck_After_Two_Unchanged_Actions()
    {
        var detector = new FrameStuckDetector(diffThreshold: 1.5, stuckAfterCount: 2);
        var frameA = new byte[FrameStuckDetector.FrameLength];
        Array.Fill(frameA, (byte)42);

        Assert.False(detector.RecordAction(frameA)); // baseline
        Assert.False(detector.RecordAction(frameA)); // 1st no-change
        Assert.True(detector.RecordAction(frameA));  // 2nd no-change -> stuck
    }

    [Fact]
    public void FrameStuckDetector_Resets_On_Visual_Or_Uia_Change()
    {
        var detector = new FrameStuckDetector(diffThreshold: 1.5, stuckAfterCount: 2);
        var frameA = new byte[FrameStuckDetector.FrameLength];
        var frameB = new byte[FrameStuckDetector.FrameLength];
        Array.Fill(frameA, (byte)20);
        Array.Fill(frameB, (byte)80);

        detector.RecordAction(frameA);
        detector.RecordAction(frameA);
        Assert.Equal(1, detector.ConsecutiveNoChange);

        Assert.False(detector.RecordAction(frameB));
        Assert.Equal(0, detector.ConsecutiveNoChange);

        detector.RecordAction(frameB, uiaChanged: true);
        Assert.Equal(0, detector.ConsecutiveNoChange);
    }

    [Fact]
    public void SetOfMarksPlanner_Skips_Passwords_Offscreen_And_OutOfViewport_And_Caps_At_150()
    {
        var viewport = PixelRect.FromBounds(0, 100, 1280, 620);
        var candidates = new List<SetOfMarksCandidate>
        {
            new("Secret Password", "Edit", PixelRect.FromBounds(100, 150, 200, 30), IsPassword: true),
            new("Bookmark", "Button", PixelRect.FromBounds(100, 60, 120, 24)), // above viewport
            new("Hidden Link", "Hyperlink", PixelRect.FromBounds(100, 200, 120, 24), IsOffscreen: true),
            new("Static Label", "Text", PixelRect.FromBounds(100, 220, 120, 24)), // non-clickable
            new("Submit", "Button", PixelRect.FromBounds(100, 260, 120, 36))
        };

        Assert.True(SetOfMarksPlanner.HasAnyPasswordField(candidates));

        var tags = SetOfMarksPlanner.Plan(candidates, viewport);
        var only = Assert.Single(tags);
        Assert.Equal(1, only.TagId);
        Assert.Equal("Submit", only.Name);
        Assert.Equal(160, only.CenterX);
        Assert.Equal(278, only.CenterY);

        var many = Enumerable.Range(0, 200)
            .Select(i => new SetOfMarksCandidate($"Btn {i}", "Button", PixelRect.FromBounds(10 + (i % 10) * 50, 120 + (i / 10) * 20, 40, 16)))
            .ToList();
        var capped = SetOfMarksPlanner.Plan(many, viewport);
        Assert.Equal(SetOfMarksPlanner.MaxTags, capped.Count);
    }

    [Fact]
    public async Task McpBridge_Clips_Document_Descendants_And_Invalidates_Cache_On_Act_And_KeyBurst()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-p1-{Guid.NewGuid():N}");
        var backend = new Phase1FakeBackend
        {
            OnForward = (tool, _) => tool == "look"
                ? new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["hwnd"] = 500,
                            ["frame"] = new JsonArray(0, 0, 1280, 720),
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 1, ["role"] = "Document", ["name"] = "Google", ["bounds"] = new JsonArray(0, 110, 1280, 610) },
                                new JsonObject { ["index"] = 2, ["parent"] = 1, ["role"] = "Hyperlink", ["name"] = "Scrolled Under Link", ["bounds"] = new JsonArray(100, 72, 220, 28) },
                                new JsonObject { ["index"] = 3, ["parent"] = 1, ["role"] = "Hyperlink", ["name"] = "Visible Result", ["bounds"] = new JsonArray(100, 180, 220, 28) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "look ok" })
                    }
                }
                : new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "act ok" })
                    }
                }
        };

        var injector = new FakeKeyBurstInjector();
        await using var server = new McpBridgeServer(backend, new SafetyPolicy { AllowGuardedForeground = true }, new AuditLogger(tempDir), keyBurstInjector: injector);
        server.ConfirmIrreversibleAsync = (_, _) => Task.FromResult(true);

        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 500 } }
        }, CancellationToken.None);

        // Only Visible Result (and Document + hwnd) should be cached; Scrolled Under Link must be excluded!
        Assert.True(server.CachedElementCount > 0);
        int genAfterLook = server.ElementCacheGeneration;

        // Verify occlusion check runs on Visible Result ([3]) and NOT on excluded [2]
        int probeCount = 0;
        server.ElementFromPointResolver = (x, y) =>
        {
            probeCount++;
            return ("Visible Result", "Hyperlink");
        };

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
                    ["window"] = 500,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[3]" })
                }
            }
        }, CancellationToken.None);

        Assert.Null(actResp!["error"]);
        Assert.Equal(1, probeCount);
        // Immediate cache invalidation after act!
        Assert.Equal(0, server.CachedElementCount);
        Assert.True(server.ElementCacheGeneration > genAfterLook);

        // Re-look and verify key_burst also invalidates cache immediately
        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 500 } }
        }, CancellationToken.None);
        Assert.True(server.CachedElementCount > 0);

        var kbResp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 4,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "key_burst",
                ["arguments"] = new JsonObject { ["window"] = 500, ["keys"] = new JsonArray("pagedown") }
            }
        }, CancellationToken.None);
        Assert.Null(kbResp!["error"]);
        Assert.Equal(0, server.CachedElementCount);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_Blocks_Occluded_Click_With_Minus32012_Before_Forwarding()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-occ-{Guid.NewGuid():N}");
        var backend = new Phase1FakeBackend
        {
            OnForward = (tool, _) => tool == "look"
                ? new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["hwnd"] = 501,
                            ["frame"] = new JsonArray(0, 0, 1280, 720),
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 7, ["role"] = "Hyperlink", ["name"] = "OpenUltron GitHub", ["bounds"] = new JsonArray(150, 220, 240, 30) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "look ok" })
                    }
                }
                : new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" }) }
                }
        };

        await using var server = new McpBridgeServer(backend, new SafetyPolicy(), new AuditLogger(tempDir));
        server.ElementFromPointResolver = (_, _) => ("Bookmarks Bar Item", "Button");

        await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 501 } }
        }, CancellationToken.None);

        var blocked = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 501,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[7]" })
                }
            }
        }, CancellationToken.None);

        Assert.Equal(-32012, blocked!["error"]!["code"]!.GetValue<int>());
        Assert.Contains("occluded", blocked["error"]!["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, backend.ActForwardCount);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_RepeatUntil_Detects_Canvas_Stuck_Via_16x16_PixelDiff()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-stuck-{Guid.NewGuid():N}");
        var backend = new Phase1FakeBackend(); // returns empty text "" like Chromium canvas games
        var injector = new FakeKeyBurstInjector();

        await using var server = new McpBridgeServer(backend, new SafetyPolicy { AllowGuardedForeground = true }, new AuditLogger(tempDir), keyBurstInjector: injector);
        server.ConfirmIrreversibleAsync = (_, _) => Task.FromResult(true);
        var staticCanvasFrame = new byte[FrameStuckDetector.FrameLength];
        Array.Fill(staticCanvasFrame, (byte)100);
        server.FrameThumbnailCapturer = _ => staticCanvasFrame;

        var resp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "repeat_until",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 777,
                    ["keys"] = new JsonArray("right", "down"),
                    ["query"] = "score",
                    ["max_rounds"] = 8
                }
            }
        }, CancellationToken.None);

        var text = resp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("status=stalled_no_pixel_change", text);
        Assert.Equal(2, injector.Calls); // stopped after 2 unchanged rounds instead of burning all 8!

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task McpBridge_KeyBurst_With_ObserveAfter_Returns_Fresh_Uia_In_Single_Call()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-kb-obs-{Guid.NewGuid():N}");
        var backend = new Phase1FakeBackend
        {
            OnForward = (tool, _) => tool == "look"
                ? new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["hwnd"] = 888,
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 10, ["role"] = "Text", ["name"] = "Score 64", ["bounds"] = new JsonArray(100, 100, 80, 24) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[10] Text \"Score 64\" | Tiles: 4, 8, 16, 32" })
                    }
                }
                : new JsonObject { ["jsonrpc"] = "2.0", ["result"] = new JsonObject() }
        };

        var injector = new FakeKeyBurstInjector();
        await using var server = new McpBridgeServer(backend, new SafetyPolicy { AllowGuardedForeground = true }, new AuditLogger(tempDir), keyBurstInjector: injector);
        server.ConfirmIrreversibleAsync = (_, _) => Task.FromResult(true);

        var resp = await server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "key_burst",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 888,
                    ["keys"] = new JsonArray("down", "left"),
                    ["observe_after"] = true,
                    ["within"] = 330
                }
            }
        }, CancellationToken.None);

        Assert.Null(resp!["error"]);
        var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("sent=2/2", text);
        Assert.Contains("[UIA_AFTER]", text);
        Assert.Contains("Score 64", text);

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
}
