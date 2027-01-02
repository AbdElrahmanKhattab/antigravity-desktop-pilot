using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class McpBridgeServerTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-bridge-{Guid.NewGuid():N}");
    private McpBridgeServer _server = null!;

    private sealed class FakeBackend : IMcpBackend
    {
        public JsonObject? LastForwardedParams { get; private set; }

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            LastForwardedParams = @params as JsonObject;
            if (method == "tools/list")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray(
                            new JsonObject { ["name"] = "windows", ["outputSchema"] = new JsonObject { ["big"] = true } },
                            new JsonObject { ["name"] = "window" },
                            new JsonObject { ["name"] = "look" },
                            new JsonObject { ["name"] = "act" },
                            new JsonObject { ["name"] = "launch" },
                            new JsonObject { ["name"] = "notifications" },
                            new JsonObject { ["name"] = "clipboard" })
                    }
                });
            }

            if (method == "tools/call" && @params?["name"]?.GetValue<string?>() == "windows")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["structuredContent"] = new JsonObject
                        {
                            ["windows"] = new JsonArray(
                                new JsonObject { ["id"] = 111, ["hwnd"] = 111, ["title"] = "Untitled - Notepad", ["process"] = "notepad.exe", ["hidden"] = false, ["width"] = 800, ["height"] = 600 },
                                new JsonObject { ["id"] = 999, ["hwnd"] = 999, ["title"] = "1Password Vault", ["process"] = "1Password.exe", ["hidden"] = false, ["width"] = 800, ["height"] = 600 },
                                new JsonObject { ["id"] = 222, ["hwnd"] = 222, ["title"] = "Hidden", ["process"] = "bg.exe", ["hidden"] = true, ["width"] = 0, ["height"] = 0 })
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
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" })
                }
            });
        }
    }

    private readonly FakeBackend _backend = new();

    public Task InitializeAsync()
    {
        _server = new McpBridgeServer(_backend, new SafetyPolicy(), new AuditLogger(_tempDir));
        _server.Start();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Normalizes_Launch_Args_Array_To_String()
    {
        await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 10,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "launch",
                ["arguments"] = new JsonObject
                {
                    ["app"] = "brave",
                    ["args"] = new JsonArray("https://www.google.com/search?q=weather+today")
                }
            }
        }, CancellationToken.None);

        var forwardedArgs = _backend.LastForwardedParams?["arguments"]?["args"];
        Assert.IsAssignableFrom<JsonValue>(forwardedArgs);
        Assert.Equal("https://www.google.com/search?q=weather+today", forwardedArgs!.GetValue<string>());
    }

    [Fact]
    public async Task Normalizes_Submit_True_And_Flat_Act_Into_Valid_Batch_Steps()
    {
        await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 11,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 178587858,
                    ["action"] = "type",
                    ["target"] = 37,
                    ["text"] = "Facebook",
                    ["submit"] = true
                }
            }
        }, CancellationToken.None);

        var steps = _backend.LastForwardedParams?["arguments"]?["steps"]?.AsArray();
        Assert.NotNull(steps);
        Assert.Equal(2, steps!.Count);
        Assert.Equal("typeText", steps[0]!["kind"]!.GetValue<string>());
        Assert.Null(steps[0]!["submit"]);
        Assert.Equal("key", steps[1]!["kind"]!.GetValue<string>());
        Assert.Equal("enter", steps[1]!["key"]!.GetValue<string>());
        Assert.Equal(37, steps[1]!["target"]!.GetValue<int>());
    }

    [Fact]
    public async Task Filters_Tools_List_And_Enforces_EStop()
    {
        var listResp = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/list",
            ["params"] = new JsonObject()
        }, CancellationToken.None);

        var toolsArr = listResp!["result"]!["tools"]!.AsArray();
        var tools = toolsArr.Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["windows", "window", "look", "act", "launch", "memory_read", "memory_save", "key_burst", "repeat_until", "screen_write", "screen_clear", "pilot_cursor", "speak"], tools);
        Assert.Null(toolsArr[0]!["outputSchema"]);

        var blocked = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "notifications", ["arguments"] = new JsonObject() }
        }, CancellationToken.None);
        Assert.Equal(-32601, blocked!["error"]!["code"]!.GetValue<int>());

        _server.IsStopped = true;
        var stopped = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "windows", ["arguments"] = new JsonObject() }
        }, CancellationToken.None);
        Assert.Equal(-32000, stopped!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Normalizes_Keys_And_Mouse_Actions()
    {
        await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 12,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["steps"] = new JsonArray(
                        new JsonObject { ["action"] = "doubleClick", ["target"] = "[1]" },
                        new JsonObject { ["action"] = "rightClick", ["target"] = "[2]" },
                        new JsonObject { ["action"] = "press", ["key"] = "Return" })
                }
            }
        }, CancellationToken.None);

        var steps = _backend.LastForwardedParams?["arguments"]?["steps"]?.AsArray();
        Assert.NotNull(steps);
        Assert.Equal("double_click", steps![0]!["kind"]!.GetValue<string>());
        Assert.Equal("right_click", steps[1]!["kind"]!.GetValue<string>());
        Assert.Equal("key", steps[2]!["kind"]!.GetValue<string>());
        Assert.Equal("enter", steps[2]!["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Blocks_Sensitive_Hwnd_And_Enforces_Loop_Guard_And_Memory_Tools()
    {
        var winResp = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 20,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "windows", ["arguments"] = new JsonObject() }
        }, CancellationToken.None);

        var filteredWins = winResp!["result"]!["structuredContent"]!["windows"]!.AsArray();
        Assert.Single(filteredWins);
        Assert.Equal(111, filteredWins[0]!["hwnd"]!.GetValue<int>());

        var blockedSensitive = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 21,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 999 } }
        }, CancellationToken.None);
        Assert.Equal(-32601, blockedSensitive!["error"]!["code"]!.GetValue<int>());

        var repeatedAct = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 22,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = 111,
                    ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[5]" })
                }
            }
        };
        Assert.Null((await _server.ProcessJsonRpcAsync(repeatedAct, CancellationToken.None))!["error"]);
        Assert.Null((await _server.ProcessJsonRpcAsync(repeatedAct, CancellationToken.None))!["error"]);
        var third = await _server.ProcessJsonRpcAsync(repeatedAct, CancellationToken.None);
        Assert.Equal(-32002, third!["error"]!["code"]!.GetValue<int>());

        var memSave = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 23,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "memory_save",
                ["arguments"] = new JsonObject { ["app"] = "demoapp", ["workflow"] = "Export", ["body"] = "Click Export then Confirm." }
            }
        }, CancellationToken.None);
        Assert.Null(memSave!["error"]);

        var memRead = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 24,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "memory_read",
                ["arguments"] = new JsonObject { ["app"] = "demoapp", ["query"] = "Export" }
            }
        }, CancellationToken.None);
        Assert.Contains("Click Export", memRead!["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var memSecret = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 25,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "memory_save",
                ["arguments"] = new JsonObject { ["app"] = "demoapp", ["workflow"] = "Bad", ["body"] = "token=AIzaSyDummyKeyValue1234567890123" }
            }
        }, CancellationToken.None);
        Assert.Equal(-32602, memSecret!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Bridge_Requires_Confirmation_After_NormalizeActArguments_Strips_Submit()
    {
        int confirmCalls = 0;
        _server.ConfirmIrreversibleAsync = (_, _) =>
        {
            confirmCalls++;
            return Task.FromResult(false); // deny
        };

        // 1. typeText with submit: true — NormalizeActArguments strips submit and appends key: enter BEFORE ValidateToolCall
        var submitResp = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 30,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = "Demo",
                    ["kind"] = "typeText",
                    ["target"] = "[1]",
                    ["text"] = "delete everything",
                    ["submit"] = true
                }
            }
        }, CancellationToken.None);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(-32001, submitResp!["error"]!["code"]!.GetValue<int>());

        // 2. Pure typeText without submit or click/enter — no false-positive confirmation
        var pureResp = await _server.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 31,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = new JsonObject
                {
                    ["window"] = "Demo",
                    ["steps"] = new JsonArray(new JsonObject
                    {
                        ["kind"] = "typeText",
                        ["target"] = "[1]",
                        ["text"] = "display information and send notes"
                    })
                }
            }
        }, CancellationToken.None);
        Assert.Equal(1, confirmCalls);
        Assert.Null(pureResp!["error"]);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
