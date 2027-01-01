using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class MouseBurstTests
{
    private sealed class FakeMouseBurstInjector : IMouseBurstInjector
    {
        public int CallCount { get; private set; }
        public long LastHwnd { get; private set; }
        public int LastPaceMs { get; private set; }
        public IReadOnlyList<MouseBurstStep> LastSteps { get; private set; } = Array.Empty<MouseBurstStep>();
        public Func<long, IReadOnlyList<MouseBurstStep>, int, Func<bool>, Action<MouseBurstPulse>?, MouseBurstResult>? Handler { get; set; }

        public Task<MouseBurstResult> SendBurstAsync(
            long targetHwnd,
            IReadOnlyList<MouseBurstStep> steps,
            int paceMs,
            Func<bool> isStopped,
            Action<MouseBurstPulse>? onStepExecuted = null,
            CancellationToken ct = default)
        {
            CallCount++;
            LastHwnd = targetHwnd;
            LastPaceMs = paceMs;
            LastSteps = steps.ToList();

            if (Handler is not null)
                return Task.FromResult(Handler(targetHwnd, steps, paceMs, isStopped, onStepExecuted));

            for (int i = 0; i < steps.Count; i++)
            {
                if (isStopped() || ct.IsCancellationRequested)
                    return Task.FromResult(new MouseBurstResult(i, i, false, true, "estop"));
                onStepExecuted?.Invoke(new MouseBurstPulse(steps[i].ScreenX, steps[i].ScreenY, i + 1, steps.Count, steps[i].Kind.ToString().ToLowerInvariant()));
            }
            return Task.FromResult(new MouseBurstResult(steps.Count, null, false, false));
        }
    }

    private sealed class RecordingBackend : IMcpBackend
    {
        public List<(string Method, JsonObject Params)> Calls { get; } = [];

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var pObj = @params is JsonObject jo ? (JsonObject)jo.DeepClone() : new JsonObject();
            Calls.Add((method, pObj));

            if (method == "tools/list")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray(
                            new JsonObject
                            {
                                ["name"] = "act",
                                ["inputSchema"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["additionalProperties"] = false,
                                    ["properties"] = new JsonObject
                                    {
                                        ["steps"] = new JsonObject { ["type"] = "array" }
                                    }
                                }
                            })
                    }
                });
            }

            if (method == "tools/call" && pObj["name"]?.GetValue<string?>() == "look")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[1] button \"OK\" @300,200" })
                    }
                });
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "nexus-ok" })
                }
            });
        }
    }

    [Fact]
    public async Task Act_PaceBurst_Executes_Coordinate_Mouse_Sequence_Locally_With_Offset_ClampedPace_And_PostLook()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mb-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            var policy = new SafetyPolicy { AllowForeground = true, AllowImages = true };

            await using var server = new McpBridgeServer(
                backend,
                policy,
                new AuditLogger(tempDir),
                mouseBurstInjector: injector)
            {
                WindowRectResolver = hwnd => hwnd == 888 ? (200, 100, 1200, 800) : null
            };

            var intents = new List<OverlayIntent>();
            var pulses = new List<MouseBurstPulse>();
            server.OverlayIntentRaised += i => intents.Add(i);
            server.BurstStepPulseRaised += p => pulses.Add(p);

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
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["pace_ms"] = 5, // clamped up to 10
                        ["then"] = "changes",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "50,60" },
                            new JsonObject { ["kind"] = "double_click", ["target"] = "100,120" },
                            new JsonObject { ["kind"] = "right_click", ["point"] = new JsonObject { ["x"] = 150, ["y"] = 180 } },
                            new JsonObject
                            {
                                ["kind"] = "drag",
                                ["from"] = new JsonObject { ["x"] = 10, ["y"] = 20 },
                                ["to"] = new JsonObject { ["x"] = 90, ["y"] = 80 }
                            })
                    }
                }
            }, CancellationToken.None);

            Assert.Null(resp!["error"]);
            Assert.False(resp["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal(1, injector.CallCount);
            Assert.Equal(888, injector.LastHwnd);
            Assert.Equal(10, injector.LastPaceMs);
            Assert.Equal(4, injector.LastSteps.Count);

            // Screen coordinates include window origin (200, 100)
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Click, 250, 160), injector.LastSteps[0]);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.DoubleClick, 300, 220), injector.LastSteps[1]);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.RightClick, 350, 280), injector.LastSteps[2]);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Drag, 210, 120, 290, 180), injector.LastSteps[3]);

            // One burst banner + 4 lightweight step pulses
            Assert.Single(intents);
            Assert.Equal("burst", intents[0].Verb);
            Assert.Equal(4, pulses.Count);

            // Zero Nexus act calls; exactly one post-burst look(show="changes")
            Assert.Single(backend.Calls);
            Assert.Equal("look", backend.Calls[0].Params["name"]!.GetValue<string>());
            Assert.Equal("changes", backend.Calls[0].Params["arguments"]!["show"]!.GetValue<string>());

            var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("\"executedSteps\":4", text);
            Assert.Contains("[UIA_AFTER]", text);
            Assert.Contains("button \"OK\"", text);

            // Upper clamp check (pace_ms = 500 -> 150)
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
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["pace_ms"] = 500,
                        ["then"] = "none",
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "55,65" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(150, injector.LastPaceMs);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Act_PaceBurst_SmartStop_On_FocusChange_Returns_Structured_Failure_And_UiaAfter()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbfocus-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector
            {
                Handler = (_, steps, _, _, pulse) =>
                {
                    pulse?.Invoke(new MouseBurstPulse(steps[0].ScreenX, steps[0].ScreenY, 1, steps.Count, "click"));
                    return new MouseBurstResult(ExecutedSteps: 1, FailedStepIndex: 1, AbortedByFocusChange: true, AbortedByStop: false, Reason: "focus_lost");
                }
            };

            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector);

            var resp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["then"] = "none", // even when then=none, Smart Stop observes UIA_AFTER on failure!
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "100,100" },
                            new JsonObject { ["kind"] = "click", ["target"] = "200,200" })
                    }
                }
            }, CancellationToken.None);

            Assert.True(resp!["result"]!["isError"]!.GetValue<bool>());
            var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("\"ok\":false", text);
            Assert.Contains("\"executedSteps\":1", text);
            Assert.Contains("\"failedStepIndex\":1", text);
            Assert.Contains("\"reason\":\"focus_lost\"", text);
            Assert.Contains("[UIA_AFTER]", text);
            Assert.Single(backend.Calls);
            Assert.Equal("look", backend.Calls[0].Params["name"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Act_PaceBurst_SmartStop_On_EmergencyStop_Skips_PostLook()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbstop-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector
            {
                Handler = (_, _, _, _, _) => new MouseBurstResult(0, 0, false, true, "estop")
            };

            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector);

            var resp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 4,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "100,100" })
                    }
                }
            }, CancellationToken.None);

            Assert.True(resp!["result"]!["isError"]!.GetValue<bool>());
            var text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("\"abortedByStop\":true", text);
            Assert.Empty(backend.Calls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Act_PaceBurst_Downgrades_To_Normal_Nexus_During_Sensitive_Session()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbsens-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            var sensitive = new SensitiveSessionState();
            sensitive.Start(new SensitiveScope
            {
                Hwnd = 500,
                Rect = new ScopeRect(100, 100, 400, 400),
                InitialWindowRect = new ScopeRect(0, 0, 1920, 1080),
                AllowImages = false,
                RedactionOptions = new RedactionOptions()
            });

            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                sensitiveState: sensitive,
                mouseBurstInjector: injector)
            {
                ConsecutiveClickDelayMs = 5
            };

            var resp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 5,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 500,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["pace_ms"] = 15,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "150,150" },
                            new JsonObject { ["kind"] = "click", ["target"] = "250,250" })
                    }
                }
            }, CancellationToken.None);

            Assert.Null(resp!["error"]);
            Assert.Equal(0, injector.CallCount);
            Assert.Equal(2, backend.Calls.Count);
            Assert.Null(backend.Calls[0].Params["arguments"]!["pace"]);
            Assert.Null(backend.Calls[0].Params["arguments"]!["pace_ms"]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Act_PaceBurst_FallsBack_To_Nexus_On_NonForeground_Or_MixedSteps_And_Strips_Pace_Args()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbfb-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector);

            // Non-foreground request with pace="burst" -> falls back to Nexus without pace/pace_ms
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
                        ["window"] = 888,
                        ["pace"] = "burst",
                        ["pace_ms"] = 20,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "100,200" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(0, injector.CallCount);
            Assert.Single(backend.Calls);
            Assert.Null(backend.Calls[0].Params["arguments"]!["pace"]);
            Assert.Null(backend.Calls[0].Params["arguments"]!["pace_ms"]);

            // Foreground request with mixed non-coordinate step (typeText) -> falls back to Nexus
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 7,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "100,200" },
                            new JsonObject { ["kind"] = "typeText", ["target"] = "[5]", ["text"] = "hi" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(0, injector.CallCount);
            Assert.Equal(2, backend.Calls.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Act_PaceBurst_Respects_SafetyPolicy_Confirmation_Gate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbsafe-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            var policy = new SafetyPolicy { AllowForeground = false, AllowGuardedForeground = true };

            await using var server = new McpBridgeServer(
                backend,
                policy,
                new AuditLogger(tempDir),
                mouseBurstInjector: injector)
            {
                ConfirmWithLeaseAsync = (_, _, _) => Task.FromResult(ApprovalDecision.Deny)
            };

            var denied = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 8,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "100,200" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(-32001, denied!["error"]!["code"]!.GetValue<int>());
            Assert.Equal(0, injector.CallCount);
            Assert.Empty(backend.Calls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ToolsList_Augments_Act_Schema_With_Pace_And_PaceMs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbsch-{Guid.NewGuid():N}");
        try
        {
            await using var server = new McpBridgeServer(new RecordingBackend(), new SafetyPolicy(), new AuditLogger(tempDir));
            var listResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 9,
                ["method"] = "tools/list",
                ["params"] = new JsonObject()
            }, CancellationToken.None);

            var actTool = listResp!["result"]!["tools"]!.AsArray()
                .OfType<JsonObject>()
                .First(t => t["name"]?.GetValue<string?>() == "act");
            var props = actTool["inputSchema"]!["properties"]!.AsObject();
            Assert.NotNull(props["pace"]);
            Assert.NotNull(props["pace_ms"]);
            Assert.Equal(10, props["pace_ms"]!["minimum"]!.GetValue<int>());
            Assert.Equal(150, props["pace_ms"]!["maximum"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Scroll_Step_Normalizes_Direction_Amount_And_Delta_Into_ScrollY_And_Works_In_Burst()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbscr-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector);

            // 1. Normal Nexus scroll with direction="down", amount=5 -> normalized to scrollY=5 & invalid keys stripped
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 10,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["steps"] = new JsonArray(new JsonObject
                        {
                            ["kind"] = "scroll",
                            ["target"] = "1350,500",
                            ["direction"] = "down",
                            ["amount"] = 5
                        })
                    }
                }
            }, CancellationToken.None);

            Assert.Single(backend.Calls);
            var forwardedStep = backend.Calls[0].Params["arguments"]!["steps"]![0]!.AsObject();
            Assert.Equal(5, forwardedStep["scrollY"]!.GetValue<int>());
            Assert.Null(forwardedStep["direction"]);
            Assert.Null(forwardedStep["amount"]);

            // 2. Top-level stray delta=-5 -> normalized to scrollY=5 and delta stripped
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 11,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["delta"] = -5,
                        ["steps"] = new JsonArray(new JsonObject
                        {
                            ["kind"] = "scroll",
                            ["target"] = "1350,500"
                        })
                    }
                }
            }, CancellationToken.None);

            var forwardedArgs2 = backend.Calls[1].Params["arguments"]!.AsObject();
            Assert.Null(forwardedArgs2["delta"]);
            Assert.Equal(5, forwardedArgs2["steps"]![0]!["scrollY"]!.GetValue<int>());

            // 3. Burst scroll routes locally through IMouseBurstInjector
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 12,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["then"] = "none",
                        ["steps"] = new JsonArray(new JsonObject
                        {
                            ["kind"] = "scroll",
                            ["target"] = "1350,500",
                            ["direction"] = "down",
                            ["amount"] = 6
                        })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(1, injector.CallCount);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Scroll, 1350, 500, ScrollX: 0, ScrollY: 6), injector.LastSteps[0]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void BrowserFastPathParser_Handles_Arabic_Conjunctions_And_Direct_Domain()
    {
        Assert.True(BrowserFastPathParser.TryParse("افتح brave وابحث عن chess.com وهات game ضد bot", out var chessIntent));
        Assert.Equal("brave", chessIntent!.BrowserApp);
        Assert.Equal("https://chess.com", chessIntent.Url);
        Assert.Null(chessIntent.SearchQuery);

        Assert.True(BrowserFastPathParser.TryParse("افتح brave وابحث عن 2048 والعبلي جيم", out var gameIntent));
        Assert.Equal("brave", gameIntent!.BrowserApp);
        Assert.Equal("2048", gameIntent.SearchQuery);

        Assert.True(BrowserFastPathParser.TryParse("افتح chrome وابحث عن wikipedia.org وافتحلي أول مقالة", out var wikiIntent));
        Assert.Equal("chrome", wikiIntent!.BrowserApp);
        Assert.Equal("https://wikipedia.org", wikiIntent.Url);
    }

    [Fact]
    public void PixelColorMatcher_Matches_Named_Hex_And_ColorDiff()
    {
        // Human Benchmark green (#4BDB6A)
        Assert.True(PixelColorMatcher.MatchesExpectColor(0x4B, 0xDB, 0x6A, "green"));
        Assert.True(PixelColorMatcher.MatchesExpectColor(0x4B, 0xDB, 0x6A, "#4BDB6A"));
        Assert.False(PixelColorMatcher.MatchesExpectColor(0x4B, 0xDB, 0x6A, "red"));

        // Human Benchmark red (#CE2636)
        Assert.True(PixelColorMatcher.MatchesExpectColor(0xCE, 0x26, 0x36, "red"));
        Assert.False(PixelColorMatcher.MatchesExpectColor(0xCE, 0x26, 0x36, "green"));

        // Color diff
        Assert.True(PixelColorMatcher.ExceedsColorDiff(0xCE, 0x26, 0x36, 0x4B, 0xDB, 0x6A, threshold: 28));
        Assert.False(PixelColorMatcher.ExceedsColorDiff(100, 100, 100, 105, 103, 98, threshold: 28));
    }

    [Fact]
    public async Task Act_PaceBurst_Supports_Wait_And_AutoRoutes_WaitChange_Pixel_Triggers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbwc-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector);

            // 1. Chimp-Test sequence: clicks + wait(ms=250) + Continue click -> ALL in 1 local burst!
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 20,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["pace_ms"] = 25,
                        ["then"] = "none",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "728,343" },
                            new JsonObject { ["kind"] = "click", ["target"] = "908,343" },
                            new JsonObject { ["kind"] = "wait", ["ms"] = 250 },
                            new JsonObject { ["kind"] = "click", ["target"] = "952,572" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(1, injector.CallCount);
            Assert.Empty(backend.Calls);
            Assert.Equal(4, injector.LastSteps.Count);
            Assert.Equal(MouseBurstKind.Wait, injector.LastSteps[2].Kind);
            Assert.Equal(250, injector.LastSteps[2].DurationMs);

            // 2. Reaction-Time trigger: wait_change auto-routes into burst even when pace wasn't explicitly set!
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 21,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["then"] = "none",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "500,400" },
                            new JsonObject { ["kind"] = "wait_change", ["target"] = "500,400", ["expect_color"] = "green", ["timeout_ms"] = 8000 },
                            new JsonObject { ["kind"] = "click", ["target"] = "500,400" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, injector.CallCount);
            Assert.Equal(3, injector.LastSteps.Count);
            Assert.Equal(MouseBurstKind.WaitChange, injector.LastSteps[1].Kind);
            Assert.Equal(500, injector.LastSteps[1].ScreenX);
            Assert.Equal(400, injector.LastSteps[1].ScreenY);
            Assert.Equal("green", injector.LastSteps[1].ExpectColor);
            Assert.Equal(8000, injector.LastSteps[1].TimeoutMs);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task NormalizeActArguments_Fixes_DragTarget_MouseDownChain_PluralKeys_Hotkey_And_NormalWaitMs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-mbnorm-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                mouseBurstInjector: injector)
            {
                ConsecutiveClickDelayMs = 5
            };

            // 1. Paint drag with target/to strings + pace="burst" -> normalized to from/to objects and runs in Win32 burst!
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 30,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["pace"] = "burst",
                        ["then"] = "none",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "drag", ["target"] = "860,450", ["to"] = "1060,450" },
                            new JsonObject { ["kind"] = "mouse_down", ["target"] = "1060,450" },
                            new JsonObject { ["kind"] = "mouse_move", ["target"] = "1060,650" },
                            new JsonObject { ["kind"] = "mouse_up", ["target"] = "860,650" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(1, injector.CallCount);
            Assert.Equal(3, injector.LastSteps.Count);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Drag, 860, 450, 1060, 450), injector.LastSteps[0]);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Drag, 1060, 450, 1060, 650), injector.LastSteps[1]);
            Assert.Equal(new MouseBurstStep(MouseBurstKind.Drag, 1060, 650, 860, 650), injector.LastSteps[2]);

            // 2. Plural "keys", "hotkey", and "Return" normalized cleanly before forwarding to Nexus
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 31,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "key", ["keys"] = "ctrl+l" },
                            new JsonObject { ["kind"] = "hotkey", ["hotkey"] = "ctrl+tab" },
                            new JsonObject { ["kind"] = "key", ["keys"] = "Return" })
                    }
                }
            }, CancellationToken.None);

            Assert.Single(backend.Calls);
            var keySteps = backend.Calls[0].Params["arguments"]!["steps"]!.AsArray();
            Assert.Equal("key", keySteps[0]!["kind"]!.GetValue<string>());
            Assert.Equal("ctrl+l", keySteps[0]!["key"]!.GetValue<string>());
            Assert.Null(keySteps[0]!["keys"]);
            Assert.Equal("key", keySteps[1]!["kind"]!.GetValue<string>());
            Assert.Equal("ctrl+tab", keySteps[1]!["key"]!.GetValue<string>());
            Assert.Null(keySteps[1]!["hotkey"]);
            Assert.Equal("enter", keySteps[2]!["key"]!.GetValue<string>());

            // 3. Normal mode wait(ms) runs locally and never forwards invalid ms property to Nexus
            backend.Calls.Clear();
            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 32,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "[1]" },
                            new JsonObject { ["kind"] = "wait", ["ms"] = 20 },
                            new JsonObject { ["kind"] = "click", ["target"] = "[2]" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, backend.Calls.Count);
            Assert.Single(backend.Calls[0].Params["arguments"]!["steps"]!.AsArray());
            Assert.Single(backend.Calls[1].Params["arguments"]!["steps"]!.AsArray());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task WaitChange_Is_Blocked_In_SensitiveSession_And_Without_Foreground()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-wcsec-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var injector = new FakeMouseBurstInjector();
            var sensitive = new SensitiveSessionState();
            sensitive.Start(new SensitiveScope
            {
                Hwnd = 888,
                Rect = new ScopeRect(0, 0, 1200, 900),
                InitialWindowRect = new ScopeRect(0, 0, 1920, 1080),
                AllowImages = false,
                RedactionOptions = new RedactionOptions()
            });

            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy { AllowForeground = true },
                new AuditLogger(tempDir),
                sensitiveState: sensitive,
                mouseBurstInjector: injector);

            var sensResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 33,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["foreground"] = true,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "wait_change", ["target"] = "500,400", ["expect_color"] = "green" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(0, injector.CallCount);
            Assert.Empty(backend.Calls);
            Assert.Contains("Sensitive Session", sensResp!["error"]!["message"]!.GetValue<string>());

            // End Sensitive Session; missing foreground=true must also return a clear error instead of forwarding to Nexus
            sensitive.End();
            var noFgResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 34,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 888,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "wait_change", ["target"] = "500,400", ["expect_color"] = "green" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(0, injector.CallCount);
            Assert.Empty(backend.Calls);
            Assert.Contains("foreground=true", noFgResp!["error"]!["message"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void OperationalRules_Include_Burst_Pacing_And_Obstacle_Recovery_Guidance()
    {
        Assert.Contains("pace=\"burst\"", AcpSessionClient.OperationalRules);
        Assert.Contains("wait_change", AcpSessionClient.OperationalRules);
        Assert.Contains("Smart Stop", AcpSessionClient.OperationalRules);
        Assert.Contains("uninstalled Blender add-on", AcpSessionClient.OperationalRules);
        Assert.Contains("CANVAS & DRAWING APPS", AcpSessionClient.OperationalRules);
    }
}
