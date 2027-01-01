using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class LivingMemoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dp-living-{Guid.NewGuid():N}");

    private sealed class TraceBackend : IMcpBackend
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
                            ["process"] = "blender.exe",
                            ["hwnd"] = 4242,
                            ["elements"] = new JsonArray(
                                new JsonObject { ["index"] = 1, ["role"] = "button", ["name"] = "Render", ["bounds"] = new JsonArray(120, 120, 80, 30) })
                        },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[1] button \"Render\"" })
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

    [Fact]
    public void DetectAppHint_Dynamically_Detects_Custom_Folders_And_Active_Foreground_Process()
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("audacity", new AppMemorySection(
            "UI Map",
            MemoryProvenance.VerifiedPc,
            "3.7.0",
            "2027-01-01",
            null,
            "- Surface: UIA-friendly.\n- Verified shortcuts: `ctrl+shift+e`",
            AppMemoryCategory.UiMap));

        // 1. Dynamic scan picks up non-hardcoded folder "audacity"
        Assert.Equal("audacity", store.DetectAppHint("Export this track in Audacity"));

        // 2. Active foreground process fallback works even when prompt never mentions the app
        Assert.Equal("blender", store.DetectAppHint("Add a subdivision modifier and render", activeProcessName: "blender.exe"));
        Assert.Equal("fl64", store.DetectAppHint("Create a 4-bar hi-hat pattern", activeProcessName: @"C:\Program Files\Image-Line\FL Studio\FL64.exe"));
        Assert.Equal("edge", store.DetectAppHint("Scroll down", activeProcessName: "msedge.exe"));

        // 3. Explicit prompt app takes priority over active foreground process
        Assert.Equal("audacity", store.DetectAppHint("Switch to audacity and export", activeProcessName: "blender.exe"));

        // 4. DesktopPilot itself, Windows shell hosts, and sensitive password managers are NEVER detected as active apps
        Assert.Null(store.DetectAppHint("hello", activeProcessName: "DesktopPilot.App.exe"));
        Assert.Null(store.DetectAppHint("hello", activeProcessName: "explorer.exe"));
        Assert.Null(store.DetectAppHint("hello", activeProcessName: "1Password.exe"));
    }

    [Fact]
    public void StructuredCategories_Persist_Parse_And_Retrieve_UiMap_Playbooks_And_Gotchas()
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("blender", new AppMemorySection(
            "UI Map",
            MemoryProvenance.VerifiedPc,
            "4.3.0",
            "2027-01-01",
            null,
            "- Surface: Canvas/Vision-assisted.\n- Verified shortcuts: `shift+a`, `f12`",
            AppMemoryCategory.UiMap));
        store.SaveSection("blender", new AppMemorySection(
            "Playbook: Render Scene",
            MemoryProvenance.VerifiedPc,
            "4.3.0",
            "2027-01-01",
            null,
            "Press F12 to render active camera.",
            AppMemoryCategory.Playbooks));
        store.SaveSection("blender", new AppMemorySection(
            "Gotchas",
            MemoryProvenance.VerifiedPc,
            "4.3.0",
            "2027-01-01",
            null,
            "- Missing Blender MCP add-on: install via Edit > Preferences > Add-ons.",
            AppMemoryCategory.Gotchas));

        var parsed = store.GetSections("blender");
        Assert.Equal(3, parsed.Count);
        Assert.Contains(parsed, s => s.Category == AppMemoryCategory.UiMap && s.WorkflowName == "UI Map");
        Assert.Contains(parsed, s => s.Category == AppMemoryCategory.Playbooks && s.WorkflowName == "Playbook: Render Scene");
        Assert.Contains(parsed, s => s.Category == AppMemoryCategory.Gotchas && s.WorkflowName == "Gotchas");

        var retrieved = store.RetrieveRelevantSections("blender", "fix missing add-on issue");
        Assert.Contains("Category: UI Map", retrieved);
        Assert.Contains("Category: Gotchas", retrieved);
        Assert.Contains("Missing Blender MCP add-on", retrieved);
    }

    [Fact]
    public void AcpSessionClient_ResolveMemoryContext_Injects_ActiveProcess_And_Suppresses_In_SensitiveMode()
    {
        var store = new AppMemoryStore(_tempDir);
        store.SaveSection("blender", new AppMemorySection(
            "UI Map",
            MemoryProvenance.VerifiedPc,
            "4.3.0",
            "2027-01-01",
            null,
            "- Surface: Hybrid UIA + Vision.\n- Verified shortcuts: `shift+a`",
            AppMemoryCategory.UiMap));

        var acp = new AcpSessionClient(workspaceDir: Path.Combine(_tempDir, "ws"), memory: store);
        var (hint, mem) = acp.ResolveMemoryContext("Add a cube to the scene", activeProcessName: "blender.exe");
        Assert.Equal("blender", hint);
        Assert.NotNull(mem);
        Assert.Contains("shift+a", mem!);

        acp.IsSensitiveMode = true;
        var (sensHint, sensMem) = acp.ResolveMemoryContext("Add a cube to the scene", activeProcessName: "blender.exe");
        Assert.Null(sensHint);
        Assert.Null(sensMem);
    }

    [Fact]
    public void AppMemoryDistiller_Extracts_UiMap_Playbook_Gotchas_And_Merges_Shortcuts_Across_Turns()
    {
        var store = new AppMemoryStore(_tempDir);
        var trace1 = new List<TurnToolTraceEntry>
        {
            new("look", "blender", "4.3.0", true, UsedVisionImage: true, UsedMouseBurst: false, [], []),
            new("act", "blender", "4.3.0", false, UsedVisionImage: false, UsedMouseBurst: false, [], [], ErrorOrGotcha: "handOff"),
            new("act", "blender", "4.3.0", true, UsedVisionImage: false, UsedMouseBurst: true, ["shift+a", "f12"], ["click \"Add\"", "key shift+a", "mouse_burst(3)", "key f12"])
        };

        var res1 = AppMemoryDistiller.DistillAndSave(store, "blender.exe", "4.3.0", "Add mesh and render", trace1, isSensitiveMode: false);
        Assert.False(res1.SkippedSensitive);
        Assert.False(res1.SkippedNoSignal);
        Assert.Equal("blender", res1.AppName);
        Assert.Equal(3, res1.SectionsUpdated);

        var sections1 = store.GetSections("blender");
        var uiMap1 = Assert.Single(sections1, s => s.Category == AppMemoryCategory.UiMap);
        Assert.Equal(MemoryProvenance.VerifiedPc, uiMap1.Provenance);
        Assert.Contains("Canvas/Vision-assisted", uiMap1.Body);
        Assert.Contains("pace=\"burst\"", uiMap1.Body);
        Assert.Contains("`shift+a`", uiMap1.Body);
        Assert.Contains("`f12`", uiMap1.Body);

        var gotchas = Assert.Single(sections1, s => s.Category == AppMemoryCategory.Gotchas);
        Assert.Contains("foreground=true", gotchas.Body);

        // Turn 2 adds a new shortcut and merges cleanly with prior UI Map shortcuts
        var trace2 = new List<TurnToolTraceEntry>
        {
            new("act", "blender", "4.3.0", true, UsedVisionImage: false, UsedMouseBurst: false, ["ctrl+s"], ["key ctrl+s"])
        };
        AppMemoryDistiller.DistillAndSave(store, "blender", "4.3.0", "Save project", trace2, isSensitiveMode: false);

        var uiMap2 = Assert.Single(store.GetSections("blender"), s => s.Category == AppMemoryCategory.UiMap);
        Assert.Contains("`shift+a`", uiMap2.Body);
        Assert.Contains("`f12`", uiMap2.Body);
        Assert.Contains("`ctrl+s`", uiMap2.Body);
    }

    [Fact]
    public void AppMemoryDistiller_Suppresses_SensitiveSession_Blocks_Secrets_And_Redacts_Pii()
    {
        var store = new AppMemoryStore(_tempDir);
        var trace = new List<TurnToolTraceEntry>
        {
            new("act", "blender", "4.3.0", true, false, false, ["ctrl+s"], ["click \"Save\"", "key ctrl+s"])
        };

        // 1. Sensitive Session -> strictly skipped, zero files written
        var sensRes = AppMemoryDistiller.DistillAndSave(store, "blender", "4.3.0", "Save file", trace, isSensitiveMode: true);
        Assert.True(sensRes.SkippedSensitive);
        Assert.Equal(0, sensRes.SectionsUpdated);
        Assert.Empty(store.ListApps());

        // 2. Sensitive app surface -> skipped
        var bankRes = AppMemoryDistiller.DistillAndSave(store, "1Password.exe", "8.0", "Open vault", trace, isSensitiveMode: false);
        Assert.True(bankRes.SkippedNoSignal);
        Assert.Empty(store.ListApps());

        // 3. Secrets & PII in prompt/trace are blocked/redacted before persistence
        var leakyTrace = new List<TurnToolTraceEntry>
        {
            new("act", "notion", "2.0", true, false, false, ["ctrl+k"],
                ["click \"Share with alice@example.com\"", "click \"Use sk-1234567890abcdefghijklmnop\"", "key ctrl+k"],
                ErrorOrGotcha: "Call +20 100 555 1234 or use AIzaSyDummySecretValue1234567890123")
        };

        var res = AppMemoryDistiller.DistillAndSave(
            store,
            "notion",
            "2.0",
            "Share note with alice@example.com using token sk-1234567890abcdefghijklmnop",
            leakyTrace,
            isSensitiveMode: false);

        Assert.True(res.SectionsUpdated >= 1);
        var rawDisk = File.ReadAllText(store.GetAppFilePath("notion"));
        Assert.DoesNotContain("sk-1234567890abcdefghijklmnop", rawDisk);
        Assert.DoesNotContain("AIzaSyDummySecretValue", rawDisk);
        Assert.DoesNotContain("alice@example.com", rawDisk);
        Assert.DoesNotContain("555 1234", rawDisk);
    }

    [Fact]
    public async Task McpBridgeServer_Records_Sanitized_TurnTrace_Without_TypedText_And_Suppresses_In_SensitiveSession()
    {
        var auditDir = Path.Combine(_tempDir, "audit");
        var store = new AppMemoryStore(Path.Combine(_tempDir, "mem"));

        await using var normalBridge = new McpBridgeServer(new TraceBackend(), new SafetyPolicy(), new AuditLogger(auditDir), store);
        await normalBridge.ProcessJsonRpcAsync(new JsonObject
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

        await normalBridge.ProcessJsonRpcAsync(new JsonObject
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
                    ["steps"] = new JsonArray(
                        new JsonObject { ["kind"] = "typeText", ["target"] = "[1]", ["text"] = "my private draft content" },
                        new JsonObject { ["kind"] = "key", ["key"] = "ctrl+s" })
                }
            }
        }, CancellationToken.None);

        var (entries, detectedApp, _) = normalBridge.TakeTurnTraceSnapshot();
        Assert.Equal("blender", detectedApp);
        Assert.Equal(2, entries.Count);
        Assert.Contains("ctrl+s", entries[1].KeysOrShortcuts);
        Assert.DoesNotContain(entries[1].ActionSteps, s => s.Contains("private draft", StringComparison.OrdinalIgnoreCase));

        // Sensitive Session -> zero trace entries ever recorded
        var sensitive = new SensitiveSessionState();
        sensitive.Start(new SensitiveScope
        {
            Hwnd = 4242,
            Rect = new ScopeRect(100, 100, 300, 300),
            InitialWindowRect = new ScopeRect(0, 0, 1920, 1080),
            AllowImages = false,
            RedactionOptions = new RedactionOptions()
        });

        await using var sensBridge = new McpBridgeServer(new TraceBackend(), new SafetyPolicy(), new AuditLogger(auditDir), store, sensitiveState: sensitive);
        await sensBridge.ProcessJsonRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "look",
                ["arguments"] = new JsonObject { ["window"] = 4242, ["show"] = "elements" }
            }
        }, CancellationToken.None);

        var (sensEntries, sensApp, _) = sensBridge.TakeTurnTraceSnapshot();
        Assert.Empty(sensEntries);
        Assert.Null(sensApp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }
}
