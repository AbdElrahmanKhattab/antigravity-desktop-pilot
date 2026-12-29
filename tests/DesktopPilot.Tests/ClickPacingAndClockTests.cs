using System.Diagnostics;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class ClickPacingAndClockTests
{
    private sealed class RecordingBackend : IMcpBackend
    {
        public List<(long TimestampMs, JsonObject Params)> Calls { get; } = [];
        public Func<int, JsonObject?, JsonObject>? ResponseFactory { get; set; }
        private readonly Stopwatch _sw = Stopwatch.StartNew();

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var pObj = @params is JsonObject jo ? (JsonObject)jo.DeepClone() : new JsonObject();
            Calls.Add((_sw.ElapsedMilliseconds, pObj));

            if (ResponseFactory is not null)
            {
                var custom = ResponseFactory(Calls.Count, pObj);
                custom["id"] = clientIdNode?.DeepClone();
                return Task.FromResult(custom);
            }

            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" })
                }
            });
        }
    }

    [Fact]
    public async Task Consecutive_Click_Steps_Are_Paced_With_120ms_Delay_And_Fast_Intermediate_Then()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-pace-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var policy = new SafetyPolicy { AllowForeground = true, AllowImages = true };
            await using var server = new McpBridgeServer(backend, policy, new AuditLogger(tempDir));
            Assert.Equal(120, server.ConsecutiveClickDelayMs);

            var overlays = new List<OverlayIntent>();
            server.OverlayIntentRaised += o => overlays.Add(o);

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
                        ["window"] = 777,
                        ["foreground"] = true,
                        ["settle_ms"] = 800,
                        ["then"] = "text",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "947,821" },
                            new JsonObject { ["kind"] = "click", ["target"] = "947,722" })
                    }
                }
            }, CancellationToken.None);

            Assert.Null(resp!["error"]);
            Assert.Equal(2, backend.Calls.Count);

            var firstArgs = backend.Calls[0].Params["arguments"]!.AsObject();
            var secondArgs = backend.Calls[1].Params["arguments"]!.AsObject();

            Assert.Equal("none", firstArgs["then"]!.GetValue<string>());
            Assert.Equal(0, firstArgs["settle_ms"]!.GetValue<int>());
            Assert.Single(firstArgs["steps"]!.AsArray());
            Assert.Equal("947,821", firstArgs["steps"]![0]!["target"]!.GetValue<string>());

            Assert.Equal("text", secondArgs["then"]!.GetValue<string>());
            Assert.Equal(800, secondArgs["settle_ms"]!.GetValue<int>());
            Assert.Single(secondArgs["steps"]!.AsArray());
            Assert.Equal("947,722", secondArgs["steps"]![0]!["target"]!.GetValue<string>());

            var gapMs = backend.Calls[1].TimestampMs - backend.Calls[0].TimestampMs;
            Assert.True(gapMs >= 90, $"Expected >= 90ms pacing gap between consecutive clicks, got {gapMs}ms.");
            Assert.Equal(2, overlays.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task NonConsecutive_Or_Mixed_Steps_Are_Not_Split()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-nosplit-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            await using var server = new McpBridgeServer(backend, new SafetyPolicy(), new AuditLogger(tempDir));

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
                        ["window"] = 777,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "[1]" },
                            new JsonObject { ["kind"] = "typeText", ["target"] = "[1]", ["text"] = "hello" },
                            new JsonObject { ["kind"] = "key", ["key"] = "enter" })
                    }
                }
            }, CancellationToken.None);

            Assert.Single(backend.Calls);
            Assert.Equal(3, backend.Calls[0].Params["arguments"]!["steps"]!.AsArray().Count);

            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 777,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "[1]" },
                            new JsonObject { ["kind"] = "wait", ["timeoutMs"] = 250 },
                            new JsonObject { ["kind"] = "click", ["target"] = "[2]" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, backend.Calls.Count);
            Assert.Equal(3, backend.Calls[1].Params["arguments"]!["steps"]!.AsArray().Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Paced_Act_Aborts_On_First_Click_HandOff_And_Carries_Updated_Observation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-abort-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend
            {
                ResponseFactory = (callIdx, _) => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "I can't do this without the mouse: can you leave me the PC for 10 seconds?"
                        })
                    }
                }
            };
            await using var server = new McpBridgeServer(backend, new SafetyPolicy(), new AuditLogger(tempDir))
            {
                ConsecutiveClickDelayMs = 10
            };

            var handOffResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 4,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 777,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "500,500" },
                            new JsonObject { ["kind"] = "click", ["target"] = "600,500" })
                    }
                }
            }, CancellationToken.None);

            Assert.Single(backend.Calls);
            var text = handOffResp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("[BRIDGE_NOTE:", text);

            // Second test: observation token is carried forward between paced chunks
            backend.Calls.Clear();
            backend.ResponseFactory = (callIdx, _) => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["result"] = new JsonObject
                {
                    ["structuredContent"] = new JsonObject { ["observation"] = $"obs-{callIdx + 1}" },
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" })
                }
            };

            await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 5,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 777,
                        ["observation"] = "obs-1",
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "500,500" },
                            new JsonObject { ["kind"] = "click", ["target"] = "600,500" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, backend.Calls.Count);
            Assert.Equal("obs-1", backend.Calls[0].Params["arguments"]!["observation"]!.GetValue<string>());
            Assert.Equal("obs-2", backend.Calls[1].Params["arguments"]!["observation"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Paced_Act_Respects_Sensitive_Session_Scope_Validation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-senspace-{Guid.NewGuid():N}");
        try
        {
            var backend = new RecordingBackend();
            var sensitive = new SensitiveSessionState();
            var scope = new SensitiveScope
            {
                Hwnd = 500,
                Rect = new ScopeRect(100, 100, 300, 300),
                InitialWindowRect = new ScopeRect(0, 0, 800, 600),
                AllowImages = false,
                RedactionOptions = new RedactionOptions()
            };
            sensitive.Start(scope);

            await using var server = new McpBridgeServer(
                backend,
                new SafetyPolicy(),
                new AuditLogger(tempDir),
                sensitiveState: sensitive)
            {
                ConsecutiveClickDelayMs = 10
            };

            // One click inside + one click outside -> blocked BEFORE forwarding either click
            var blocked = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 6,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 500,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "150,150" },
                            new JsonObject { ["kind"] = "click", ["target"] = "750,550" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(-32010, blocked!["error"]!["code"]!.GetValue<int>());
            Assert.Empty(backend.Calls);

            // Both clicks inside approved scope -> allowed and paced
            var allowed = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 7,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 500,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "click", ["target"] = "150,150" },
                            new JsonObject { ["kind"] = "click", ["target"] = "250,250" })
                    }
                }
            }, CancellationToken.None);

            Assert.Null(allowed!["error"]);
            Assert.Equal(2, backend.Calls.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void OperationalRules_Include_TimeAware_Clock_Pressure_Guidance()
    {
        Assert.Contains("TIME-AWARE / CLOCK PRESSURE", AcpSessionClient.OperationalRules);
        Assert.Contains("600–800 ms", AcpSessionClient.OperationalRules);
        Assert.Contains("remaining clock", AcpSessionClient.OperationalRules);
    }
}
