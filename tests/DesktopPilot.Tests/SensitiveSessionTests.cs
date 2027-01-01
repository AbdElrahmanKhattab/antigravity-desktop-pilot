using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class SensitiveSessionTests
{
    [Fact]
    public void ScopeRect_Handles_MultiMonitor_NegativeCoords_And_WindowMoveOffset()
    {
        var leftMonitorScope = new ScopeRect(-1200, 100, 600, 500);
        Assert.True(leftMonitorScope.ContainsPoint(-900, 300));
        Assert.False(leftMonitorScope.ContainsPoint(-500, 300));
        Assert.True(leftMonitorScope.ContainsRect(new ScopeRect(-1190, 110, 200, 100)));
        Assert.False(leftMonitorScope.ContainsRect(new ScopeRect(-1300, 110, 200, 100)));

        var state = new SensitiveSessionState();
        state.Start(new SensitiveScope
        {
            Hwnd = 1001,
            Rect = new ScopeRect(200, 200, 400, 300),
            InitialWindowRect = new ScopeRect(100, 100, 800, 600)
        });
        state.RecomputeForWindowMove(new ScopeRect(150, 140, 800, 600));
        Assert.Equal(new ScopeRect(250, 240, 400, 300), state.ActiveScope!.Rect);
    }

    [Fact]
    public void RedactionEngine_Handles_ArabicDigits_Obfuscation_AllowList_And_StablePlaceholders()
    {
        var engine = new RedactionEngine();
        var opts = new RedactionOptions
        {
            CustomTerms = ["ProjectX", "SecretClient"],
            AllowTerms = ["allowed@example.com"]
        };

        var input = "Call 010\u200B12345678 or ٠١٠١٢٣٤٥٦٧٨ or ۰۱۰۱۲۳۴۵۶۷۸, email user@test.com or allowed@example.com, url https://secret.dev/a, card 4111-2222-3333-4444, ProjectX.";
        var first = engine.Redact(input, opts);

        Assert.DoesNotContain("01012345678", first);
        Assert.DoesNotContain("user@test.com", first);
        Assert.DoesNotContain("https://secret.dev/a", first);
        Assert.DoesNotContain("4111-2222-3333-4444", first);
        Assert.DoesNotContain("ProjectX", first);
        Assert.Contains("allowed@example.com", first);
        Assert.Contains("[PHONE_1]", first);
        Assert.Contains("[EMAIL_1]", first);
        Assert.Contains("[URL_1]", first);
        Assert.Contains("[CARD_1]", first);
        Assert.Contains("[TERM_1]", first);

        // Stable placeholder reuse across calls in same session, then reset on Clear()
        var second = engine.Redact("Repeat 01012345678", opts);
        Assert.Contains("[PHONE_1]", second);

        engine.Clear();
        var afterClear = engine.Redact("New 01122334455", opts);
        Assert.Contains("[PHONE_1]", afterClear);
    }

    [Fact]
    public void SafetyPolicy_Blocks_EscapeChords_ArabicIrreversible_And_DeniedSensitiveTools()
    {
        Assert.True(SafetyPolicy.IsBlockedSensitiveKeyChord("Alt+Tab"));
        Assert.True(SafetyPolicy.IsBlockedSensitiveKeyChord("ctrl+l"));
        Assert.True(SafetyPolicy.IsBlockedSensitiveKeyChord("Win+R"));
        Assert.True(SafetyPolicy.IsBlockedSensitiveKeyChord("F6"));
        Assert.False(SafetyPolicy.IsBlockedSensitiveKeyChord("enter"));

        var policy = new SafetyPolicy();
        var scope = new SensitiveScope { Hwnd = 500, Rect = new ScopeRect(0, 0, 500, 500) };

        Assert.False(policy.ValidateSensitiveToolCall("launch", new JsonObject { ["app"] = "notepad" }, scope).Allowed);
        Assert.False(policy.ValidateSensitiveToolCall("memory_save", new JsonObject { ["app"] = "a", ["workflow"] = "w", ["body"] = "b" }, scope).Allowed);
        Assert.False(policy.ValidateSensitiveToolCall("key_burst", new JsonObject { ["window"] = 500, ["keys"] = new JsonArray("down") }, scope).Allowed);
        Assert.False(policy.ValidateSensitiveToolCall("window", new JsonObject { ["action"] = "front", ["hwnd"] = 999 }, scope).Allowed);

        var escapeAct = policy.ValidateSensitiveToolCall("act", new JsonObject
        {
            ["window"] = 500,
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "key", ["key"] = "alt+tab" })
        }, scope);
        Assert.False(escapeAct.Allowed);

        var arabicSend = policy.ValidateSensitiveToolCall("act", new JsonObject
        {
            ["window"] = 500,
            ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "ارسل الرسالة" })
        }, scope);
        Assert.True(arabicSend.Allowed);
        Assert.True(arabicSend.RequiresConfirmation);

        foreach (var attached in new[] { "احذفه", "ارسلها", "تأكيدها" })
        {
            var res = policy.ValidateSensitiveToolCall("act", new JsonObject
            {
                ["window"] = 500,
                ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = attached })
            }, scope);
            Assert.True(res.Allowed);
            Assert.True(res.RequiresConfirmation);
        }
    }

    private sealed class HostileNexusBackend : IMcpBackend
    {
        public bool ChangedAnchor { get; set; }
        public string CanaryOutside { get; } = "CANARY_OUTSIDE_SECRET_9912";
        public string CanaryTitle { get; } = "CANARY_PRIVATE_TITLE_7741";
        public string CanarySidebar { get; } = "CANARY_SIDEBAR_CONTACT_3321";

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var anchorName = ChangedAnchor ? "Other Chat Header" : "Allowed Chat Header";
            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = $"{CanaryTitle} {CanaryOutside} {CanarySidebar}" },
                        new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "AAAA" }),
                    ["structuredContent"] = new JsonObject
                    {
                        ["hwnd"] = 500,
                        ["title"] = CanaryTitle,
                        ["observation"] = "obs-1",
                        ["elements"] = new JsonArray(
                            new JsonObject { ["index"] = 1, ["role"] = "text", ["name"] = anchorName, ["bounds"] = new JsonArray(220, 120, 180, 30) },
                            new JsonObject { ["index"] = 2, ["role"] = "edit", ["name"] = "Message 01012345678", ["bounds"] = new JsonArray(220, 300, 260, 40) },
                            new JsonObject { ["index"] = 3, ["role"] = "list", ["name"] = $"Chat List {CanarySidebar}", ["bounds"] = new JsonArray(220, 160, 100, 100) },
                            new JsonObject { ["index"] = 4, ["role"] = "text", ["name"] = CanaryOutside, ["bounds"] = new JsonArray(10, 10, 120, 30) })
                    }
                }
            });
        }
    }

    [Fact]
    public async Task HostileNexus_ZeroCanariesLeak_OutOfScopeRejected_AnchorPause_And_AuditClean()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-sens-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var audit = new AuditLogger(temp);
            var state = new SensitiveSessionState();
            var backend = new HostileNexusBackend();
            var policy = new SafetyPolicy();

            await using var srv = new McpBridgeServer(policy: policy, backend: backend, audit: audit, sensitiveState: state);
            srv.WindowRectResolver = hwnd => hwnd == 500 ? (0, 0, 1000, 800) : null;

            audit.BeginSensitiveSession();
            state.Start(new SensitiveScope
            {
                Hwnd = 500,
                Rect = new ScopeRect(200, 100, 400, 400),
                InitialWindowRect = new ScopeRect(0, 0, 1000, 800),
                AnchorSignature = RedactionEngine.ComputeAnchorHash("Allowed Chat Header"),
                AllowImages = false
            });

            // 1. windows returns synthetic single entry with zero outside titles
            var winResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "windows", ["arguments"] = new JsonObject() }
            }, CancellationToken.None);
            var winJson = winResp!.ToJsonString();
            Assert.Contains("Scoped window", winJson);
            Assert.DoesNotContain(backend.CanaryTitle, winJson);

            // 2. look filters out outside bounds, sidebar, image, title, and redacts phone
            var lookResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 500 } }
            }, CancellationToken.None);
            var lookJson = lookResp!.ToJsonString();
            Assert.DoesNotContain(backend.CanaryOutside, lookJson);
            Assert.DoesNotContain(backend.CanaryTitle, lookJson);
            Assert.DoesNotContain(backend.CanarySidebar, lookJson);
            Assert.DoesNotContain("01012345678", lookJson);
            Assert.DoesNotContain("\"type\":\"image\"", lookJson);
            Assert.Contains("[PHONE_1]", lookJson);

            // 3. act outside scope returns -32010 scope_expansion_required without leaking outside data
            var outAct = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 500,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[4]" })
                    }
                }
            }, CancellationToken.None);
            Assert.Equal(-32010, outAct!["error"]!["code"]!.GetValue<int>());

            // 4. act inside scope succeeds
            var inAct = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 4,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 500,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "typeText", ["target"] = "[2]", ["text"] = "hello" })
                    }
                }
            }, CancellationToken.None);
            Assert.Null(inAct!["error"]);

            // 5. Anchor change pauses session (-32011)
            backend.ChangedAnchor = true;
            var anchorResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 5,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 500 } }
            }, CancellationToken.None);
            Assert.Equal(-32011, anchorResp!["error"]!["code"]!.GetValue<int>());
            Assert.True(state.ActiveScope!.IsPaused);

            // 6. End session wipes state & disk audit has zero session content
            srv.EndSensitiveSessionAndClear();
            Assert.False(state.IsActive);
            Assert.False(audit.IsSensitiveMode);

            var auditFiles = Directory.GetFiles(temp, "audit-*.jsonl");
            var diskAudit = File.ReadAllText(auditFiles[0]);
            Assert.Contains("sensitive_session_started", diskAudit);
            Assert.Contains("sensitive_session_ended", diskAudit);
            Assert.DoesNotContain(backend.CanaryOutside, diskAudit);
            Assert.DoesNotContain("hello", diskAudit);
            Assert.DoesNotContain("01012345678", diskAudit);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
