using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class VisionCoordinateGridTests
{
    private sealed class ImageBackend(byte[] rawImageBytes, string mimeType = "image/webp") : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = "window 15730330 observation obs-1" },
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["mimeType"] = mimeType,
                            ["data"] = Convert.ToBase64String(rawImageBytes)
                        })
                }
            });
    }

    [Fact]
    public async Task McpBridge_Annotates_Look_And_Act_Images_With_Coordinate_Grid_And_Hint()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-vgrid-{Guid.NewGuid():N}");
        try
        {
            var rawBytes = new byte[] { 1, 2, 3, 4 };
            var stampedBytes = new byte[] { 9, 8, 7, 6, 5 };
            int annotatorCalls = 0;

            var policy = new SafetyPolicy { AllowImages = true, AllowForeground = true };
            await using var server = new McpBridgeServer(new ImageBackend(rawBytes), policy, new AuditLogger(tempDir))
            {
                VisionImageAnnotator = (bytes, mime) =>
                {
                    annotatorCalls++;
                    Assert.Equal(rawBytes, bytes);
                    Assert.Equal("image/webp", mime);
                    return (stampedBytes, "image/jpeg", 1920, 1032);
                }
            };

            var lookResp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject { ["window"] = 15730330, ["show"] = "both" }
                }
            }, CancellationToken.None);

            Assert.Equal(1, annotatorCalls);
            var lookContent = lookResp!["result"]!["content"]!.AsArray();
            Assert.Contains("[VISION_GRID: 1920x1032 px", lookContent[0]!["text"]!.GetValue<string>());
            Assert.Equal("image/jpeg", lookContent[1]!["mimeType"]!.GetValue<string>());
            Assert.Equal(Convert.ToBase64String(stampedBytes), lookContent[1]!["data"]!.GetValue<string>());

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
                        ["window"] = 15730330,
                        ["foreground"] = true,
                        ["then"] = "both",
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "850,820" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, annotatorCalls);
            var actContent = actResp!["result"]!["content"]!.AsArray();
            Assert.Contains("[VISION_GRID: 1920x1032 px", actContent[0]!["text"]!.GetValue<string>());
            Assert.Equal("image/jpeg", actContent[1]!["mimeType"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task McpBridge_Skips_VisionGridAnnotator_During_Sensitive_Session()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-vsens-{Guid.NewGuid():N}");
        try
        {
            var rawBytes = new byte[] { 1, 2, 3, 4 };
            var croppedBytes = new byte[] { 7, 7, 7 };
            bool annotatorCalled = false;
            bool cropperCalled = false;

            var sensitive = new SensitiveSessionState();
            sensitive.Start(new SensitiveScope
            {
                Hwnd = 500,
                Rect = new ScopeRect(100, 100, 400, 400),
                InitialWindowRect = new ScopeRect(0, 0, 1920, 1080),
                AllowImages = true,
                RedactionOptions = new RedactionOptions()
            });

            var policy = new SafetyPolicy { AllowImages = true };
            await using var server = new McpBridgeServer(
                new ImageBackend(rawBytes),
                policy,
                new AuditLogger(tempDir),
                sensitiveState: sensitive)
            {
                SensitiveImageCropper = (_, _, _) => { cropperCalled = true; return croppedBytes; },
                VisionImageAnnotator = (_, _) => { annotatorCalled = true; return (rawBytes, "image/jpeg", 100, 100); }
            };

            var resp = await server.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject { ["window"] = 500, ["show"] = "both" }
                }
            }, CancellationToken.None);

            Assert.Null(resp!["error"]);
            Assert.True(cropperCalled);
            Assert.False(annotatorCalled);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task McpBridge_Offsets_Coordinate_Overlay_By_Window_Origin_On_NonMaximized_Windows()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-voff-{Guid.NewGuid():N}");
        try
        {
            var policy = new SafetyPolicy { AllowForeground = true };
            var overlays = new List<OverlayIntent>();
            await using var server = new McpBridgeServer(new ImageBackend([1]), policy, new AuditLogger(tempDir))
            {
                WindowRectResolver = hwnd => hwnd == 101 ? (300, 150, 1000, 800) : (-8, -8, 1936, 1048)
            };
            server.OverlayIntentRaised += o => overlays.Add(o);

            // Non-maximized window at (300, 150): target "100,200" -> screen (400, 350) -> rect X=376, Y=326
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
                        ["window"] = 101,
                        ["foreground"] = true,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "100,200" })
                    }
                }
            }, CancellationToken.None);

            // Maximized window at (-8, -8): negative border clamped to (0, 0) -> screen (100, 200) -> rect X=76, Y=176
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
                        ["window"] = 202,
                        ["foreground"] = true,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "100,200" })
                    }
                }
            }, CancellationToken.None);

            Assert.Equal(2, overlays.Count);
            Assert.Equal(376, overlays[0].X);
            Assert.Equal(326, overlays[0].Y);
            Assert.Equal(76, overlays[1].X);
            Assert.Equal(176, overlays[1].Y);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void OperationalRules_Include_Vision_Coordinate_Grid_Guidance()
    {
        Assert.Contains("100px coordinate grid", AcpSessionClient.OperationalRules);
        Assert.Contains("200px `(x,y)` intersection labels", AcpSessionClient.OperationalRules);
    }
}
