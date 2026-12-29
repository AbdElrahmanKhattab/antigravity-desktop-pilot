using System.Text.Json.Nodes;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Settings;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class PreferencesQuotaAndOverlayTests
{
    [Fact]
    public void UserPreferencesStore_RoundTrips_And_Handles_Missing_Or_Corrupt()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-prefs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var path = Path.Combine(temp, "settings.json");
            var store = new UserPreferencesStore(path);

            var def = store.Load();
            Assert.Equal("gemini-4-hydrogen-medium", def.SelectedModel);
            Assert.True(def.BringLaunchedAppsToFront);

            var custom = def with
            {
                SelectedModel = "gemini-helium-medium",
                VisualFallbackEnabled = false,
                BringLaunchedAppsToFront = false,
                OrbLeft = 420.5,
                OrbTop = 55.0
            };
            store.Save(custom);

            var reloaded = store.Load();
            Assert.Equal("gemini-helium-medium", reloaded.SelectedModel);
            Assert.False(reloaded.VisualFallbackEnabled);
            Assert.False(reloaded.BringLaunchedAppsToFront);
            Assert.Equal(420.5, reloaded.OrbLeft);
            Assert.Equal(55.0, reloaded.OrbTop);

            File.WriteAllText(path, "{corrupt json");
            Assert.Equal("gemini-4-hydrogen-medium", store.Load().SelectedModel);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void UserPreferencesStore_DefaultPath_Uses_SettingsJson()
    {
        var defaultStore = new UserPreferencesStore();
        Assert.Equal("settings.json", Path.GetFileName(defaultStore.FilePath));
        Assert.Contains("AntigravityDesktopPilot", defaultStore.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SessionQuotaTracker_Tracks_Session_Daily_And_Health()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-quota-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var path = Path.Combine(temp, "quota.json");
            var tracker = new SessionQuotaTracker(path);
            Assert.Equal("Healthy", tracker.GetContextHealth(100_000));

            tracker.RecordTurn(new AcpUsage(50_000, 10_000, 1000, 0, 70_000));
            Assert.Equal("Growing", tracker.GetContextHealth(100_000));
            Assert.Equal(70_000, tracker.DailyTotalTokens);

            tracker.RecordTurn(new AcpUsage(30_000, 5_000, 500, 0, 35_000));
            Assert.Equal("Reset Recommended", tracker.GetContextHealth(100_000));
            Assert.Equal(105_000, tracker.SessionTotalTokens);

            tracker.ResetSession();
            Assert.Equal(0, tracker.SessionTotalTokens);
            Assert.Equal(105_000, tracker.DailyTotalTokens);
            Assert.Equal("Healthy", tracker.GetContextHealth(100_000));

            var reloaded = new SessionQuotaTracker(path);
            Assert.Equal(2, reloaded.DailyTurns);
            Assert.Equal(105_000, reloaded.DailyTotalTokens);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void VersionDetector_And_MemoryCrud_Work()
    {
        Assert.Equal("132.0.6834.83", WindowsAppVersionDetector.NormalizeVersion("132.0.6834.83+abc123"));
        Assert.Null(WindowsAppVersionDetector.NormalizeVersion("   "));

        var temp = Path.Combine(Path.GetTempPath(), $"dp-memcrud-{Guid.NewGuid():N}");
        try
        {
            var store = new AppMemoryStore(temp);
            store.EnsureStarterMemories();
            var apps = store.ListApps();
            Assert.Contains("chrome", apps);
            Assert.Contains("capcut", apps);

            var sections = store.GetSections("chrome");
            Assert.NotEmpty(sections);
            Assert.True(store.DeleteSection("chrome", sections[0].WorkflowName));
            Assert.Empty(store.GetSections("chrome"));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    private sealed class FakeDynamicBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var name = @params?["name"]?.GetValue<string?>();
            if (method == "tools/call" && name == "look")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "elements" }),
                        ["structuredContent"] = new JsonObject
                        {
                            ["app"] = "chrome",
                            ["processId"] = 4242,
                            ["hwnd"] = 55555,
                            ["elements"] = new JsonArray(
                                new JsonObject
                                {
                                    ["index"] = 37,
                                    ["name"] = "Address and search bar",
                                    ["bounds"] = new JsonArray(510, 82, 640, 36)
                                })
                        }
                    }
                });
            }

            if (method == "tools/call" && name == "launch")
            {
                return Task.FromResult(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = clientIdNode?.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "opened" }),
                        ["structuredContent"] = new JsonObject
                        {
                            ["status"] = "opened",
                            ["nativeWindow"] = 77777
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

    private sealed class FakeVersionDetector : IAppVersionDetector
    {
        public string? TryGetVersionByPid(int pid) => pid == 4242 ? "132.0.0.1" : null;
        public string? TryGetVersionByProcessName(string processName) => null;
    }

    [Fact]
    public async Task Bridge_Parses_Array_Bounds_Activates_Launched_Window_And_Detects_Stale_Version()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-dyn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var mem = new AppMemoryStore(Path.Combine(temp, "mem"));
            mem.SaveSection("chrome", new AppMemorySection("Nav", MemoryProvenance.VerifiedPc, "131.0.0.1", "2026-12-01", null, "Ctrl+L"));

            await using var srv = new McpBridgeServer(
                new FakeDynamicBackend(),
                new SafetyPolicy(),
                new AuditLogger(Path.Combine(temp, "logs")),
                mem,
                new FakeVersionDetector());

            OverlayIntent? lastIntent = null;
            srv.OverlayIntentRaised += intent => lastIntent = intent;

            long activatedHwnd = 0;
            srv.BringLaunchedAppsToFront = true;
            srv.LaunchedWindowActivated = hwnd => activatedHwnd = hwnd;

            // 1. look caches JsonArray bounds [510, 82, 640, 36] AND marks old v131 memory stale
            var lookResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 55555, ["show"] = "elements" } }
            }, CancellationToken.None);

            Assert.Equal(MemoryProvenance.Stale, mem.GetSections("chrome")[0].Provenance);
            Assert.Contains("marked stale", lookResp!["result"]!["content"]![1]!["text"]!.GetValue<string>());

            // 2. act resolves real cached element bounds (not hardcoded 240,200)
            await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 55555,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[37]" })
                    }
                }
            }, CancellationToken.None);

            Assert.NotNull(lastIntent);
            Assert.Equal(510, lastIntent!.X);
            Assert.Equal(82, lastIntent.Y);
            Assert.Equal(640, lastIntent.Width);
            Assert.Equal(36, lastIntent.Height);

            // 3. launch activates returned nativeWindow hwnd when BringLaunchedAppsToFront=true
            await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "launch", ["arguments"] = new JsonObject { ["app"] = "chrome" } }
            }, CancellationToken.None);
            Assert.Equal(77777, activatedHwnd);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void AgyUsageClient_Parses_Real_Usage_Json()
    {
        var sampleJson = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    {
                      "id": "gemini-weekly",
                      "name": "Weekly Limit Remaining",
                      "description": "You have used some of your weekly limit.",
                      "window": "weekly",
                      "remaining_fraction": 0.8934,
                      "reset_time": "2026-12-27T17:53:46Z"
                    },
                    {
                      "id": "gemini-5h",
                      "name": "Five Hour Limit Remaining",
                      "description": "You have used some of your 5-hour limit.",
                      "window": "5h",
                      "remaining_fraction": 0.8569,
                      "reset_time": "2026-12-21T15:49:15Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    { "id": "3p-weekly", "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 1.0 }
                  ]
                }
              ]
            }
          }
        }
        """;

        var snap = AgyUsageClient.ParseUsageJson(sampleJson);
        Assert.Null(snap.Error);
        Assert.Equal(2, snap.Groups.Count);
        Assert.Equal("Gemini Models", snap.Groups[0].Name);
        Assert.Equal(0.8934, snap.Groups[0].Buckets[0].RemainingFraction, 4);
        Assert.Equal(0.8569, snap.Groups[0].Buckets[1].RemainingFraction, 4);
        Assert.Equal("5h", snap.Groups[0].Buckets[1].Window);
    }

    private sealed class CapturingBackend : IMcpBackend
    {
        public JsonObject? LastArgs { get; private set; }
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            LastArgs = @params?["arguments"] as JsonObject;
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
    public async Task Bridge_Strips_Redundant_Selector_On_Repeated_Key_Steps()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-fast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var backend = new CapturingBackend();
            await using var srv = new McpBridgeServer(backend, new SafetyPolicy(), new AuditLogger(temp));

            var docSelector = new JsonObject { ["name"] = "2048 Game", ["role"] = "document" };
            await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 123,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["kind"] = "key", ["key"] = "down", ["selector"] = docSelector.DeepClone() },
                            new JsonObject { ["kind"] = "key", ["key"] = "right", ["selector"] = docSelector.DeepClone() },
                            new JsonObject { ["kind"] = "key", ["key"] = "left", ["selector"] = docSelector.DeepClone() })
                    }
                }
            }, CancellationToken.None);

            var steps = backend.LastArgs?["steps"]?.AsArray();
            Assert.NotNull(steps);
            Assert.Equal(3, steps!.Count);
            Assert.NotNull(steps[0]!["selector"]);
            Assert.Null(steps[1]!["selector"]);
            Assert.Null(steps[2]!["selector"]);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    private sealed class LargeActBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            var name = @params?["name"]?.GetValue<string?>();
            var bigText = new string('X', 8000);
            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = name == "act" ? bigText : "compact-look" }),
                    ["structuredContent"] = new JsonObject
                    {
                        ["hwnd"] = 55555,
                        ["elements"] = new JsonArray(new JsonObject { ["index"] = 1, ["bounds"] = new JsonArray(10, 20, 30, 40) })
                    }
                }
            });
        }
    }

    [Fact]
    public async Task Bridge_Compacts_Act_And_Look_Responses_To_Prevent_Truncation()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-compact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            await using var srv = new McpBridgeServer(new LargeActBackend(), new SafetyPolicy(), new AuditLogger(temp));

            OverlayIntent? intent = null;
            srv.OverlayIntentRaised += i => intent = i;

            var lookResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "look", ["arguments"] = new JsonObject { ["window"] = 55555, ["show"] = "elements" } }
            }, CancellationToken.None);

            Assert.Null(lookResp!["result"]!["structuredContent"]);

            var actResp = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 55555,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = "[1]" })
                    }
                }
            }, CancellationToken.None);

            Assert.NotNull(intent);
            Assert.Equal(10, intent!.X);
            Assert.Null(actResp!["result"]!["structuredContent"]);
            var actText = actResp["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.True(actText.Length < 5500);
            Assert.Contains("[compacted by DesktopPilot bridge]", actText);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public async Task Bridge_Foreground_Lease_Applies_Only_To_Same_Window_And_Resets_On_Turn_Or_Stop()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-lease-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var policy = new SafetyPolicy { AllowGuardedForeground = true };
            await using var srv = new McpBridgeServer(new CapturingBackend(), policy, new AuditLogger(temp));

            int promptCount = 0;
            srv.ConfirmWithLeaseAsync = (_, _, canLease) =>
            {
                promptCount++;
                return Task.FromResult(canLease ? ApprovalDecision.AllowForTask : ApprovalDecision.AllowOnce);
            };

            JsonObject MakeFgAct(int id, int win, string target = "[1]") => new()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "act",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = win,
                        ["foreground"] = true,
                        ["steps"] = new JsonArray(new JsonObject { ["kind"] = "click", ["target"] = target })
                    }
                }
            };

            // First call on window 111 prompts and grants AllowForTask
            await srv.ProcessJsonRpcAsync(MakeFgAct(1, 111), CancellationToken.None);
            Assert.Equal(1, promptCount);

            // Second call on same window 111 reuses lease (no prompt)
            await srv.ProcessJsonRpcAsync(MakeFgAct(2, 111, "[2]"), CancellationToken.None);
            Assert.Equal(1, promptCount);

            // Different window 222 still prompts
            await srv.ProcessJsonRpcAsync(MakeFgAct(3, 222), CancellationToken.None);
            Assert.Equal(2, promptCount);

            // Irreversible keyword ("delete") still prompts even on leased window 111
            await srv.ProcessJsonRpcAsync(MakeFgAct(4, 111, "Delete File"), CancellationToken.None);
            Assert.Equal(3, promptCount);

            // ResetTurnState clears leases
            srv.ResetTurnState();
            await srv.ProcessJsonRpcAsync(MakeFgAct(5, 111, "[3]"), CancellationToken.None);
            Assert.Equal(4, promptCount);

            // RevokeLeases clears leases
            srv.RevokeLeases();
            await srv.ProcessJsonRpcAsync(MakeFgAct(6, 111, "[4]"), CancellationToken.None);
            Assert.Equal(5, promptCount);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void TaskAnalyticsStore_Computes_Quota_Delta_And_Aggregates_Model_Summaries()
    {
        var before = new AccountUsageSnapshot(DateTime.UtcNow, [
            new QuotaGroup("Gemini Models", null, [
                new QuotaBucket("gemini-5h", "5h", "5h", 0.90, null, null),
                new QuotaBucket("gemini-weekly", "Weekly", "weekly", 0.90, null, null)
            ])
        ]);
        var after = new AccountUsageSnapshot(DateTime.UtcNow, [
            new QuotaGroup("Gemini Models", null, [
                new QuotaBucket("gemini-5h", "5h", "5h", 0.87, null, null),
                new QuotaBucket("gemini-weekly", "Weekly", "weekly", 0.885, null, null)
            ])
        ]);

        var (d5h, dWk, r5h, rWk) = TaskAnalyticsStore.ComputeQuotaDelta(before, after);
        Assert.Equal(3.0, d5h);
        Assert.Equal(1.5, dWk);
        Assert.Equal(87.0, r5h);
        Assert.Equal(88.5, rWk);

        var temp = Path.Combine(Path.GetTempPath(), $"dp-ana-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var store = new TaskAnalyticsStore(Path.Combine(temp, "analytics.jsonl"));
            store.Append(new TaskAnalyticsEntry(DateTime.UtcNow, "gemini-4-hydrogen-medium", "task1", 4000, 3, 1000, 500, 100, 0, 1600, 1.0, 0.5, 89, 89.5, "end_turn"));
            store.Append(new TaskAnalyticsEntry(DateTime.UtcNow, "gemini-4-hydrogen-medium", "task2", 6000, 5, 2000, 1000, 200, 0, 3200, 2.0, 1.0, 87, 88.5, "end_turn"));
            store.Append(new TaskAnalyticsEntry(DateTime.UtcNow, "gemini-helium-low", "task3", 2000, 2, 800, 400, 80, 0, 1280, 0.5, 0.25, 86.5, 88.25, "end_turn"));

            var summaries = store.GetModelSummaries();
            Assert.Equal(2, summaries.Count);
            Assert.Equal("gemini-4-hydrogen-medium", summaries[0].ModelId);
            Assert.Equal(2, summaries[0].TaskCount);
            Assert.Equal(5.0, summaries[0].AvgDurationSec, 2);
            Assert.Equal(1.5, summaries[0].AvgDelta5hPercent, 2);
            Assert.Equal("gemini-helium-low", summaries[1].ModelId);
            Assert.Equal(2.0, summaries[1].AvgDurationSec, 2);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    private sealed class FakeKeyBurstInjector : IKeyBurstInjector
    {
        public int Calls { get; private set; }
        public int TotalKeys { get; private set; }

        public Task<KeyBurstResult> SendBurstAsync(long targetHwnd, IReadOnlyList<string> keys, int delayMs, Func<bool> isStopped, CancellationToken ct = default)
        {
            Calls++;
            TotalKeys += keys.Count;
            return Task.FromResult(new KeyBurstResult(keys.Count, false, false));
        }
    }

    private sealed class RepeatBackend : IMcpBackend
    {
        public int LookCount { get; private set; }
        public bool StallMode { get; set; }

        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
        {
            LookCount++;
            string text = StallMode ? "Score 24" : (LookCount >= 3 ? "Score 108" : $"Score {LookCount * 30}");
            return Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text })
                }
            });
        }
    }

    [Fact]
    public async Task Bridge_RepeatUntil_Matches_Number_And_Detects_Stall()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"dp-rep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var policy = new SafetyPolicy { AllowGuardedForeground = true };
            var injector = new FakeKeyBurstInjector();
            var backend = new RepeatBackend();
            await using var srv = new McpBridgeServer(backend, policy, new AuditLogger(temp), keyBurstInjector: injector);

            int prompts = 0;
            srv.ConfirmWithLeaseAsync = (_, _, _) => { prompts++; return Task.FromResult(ApprovalDecision.AllowForTask); };

            var winMatch = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "repeat_until",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 555,
                        ["keys"] = new JsonArray("down", "right"),
                        ["query"] = "Score",
                        ["until_number_gte"] = 100,
                        ["max_rounds"] = 6
                    }
                }
            }, CancellationToken.None);

            var matchText = winMatch!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("status=matched_number", matchText);
            Assert.Contains("rounds=3", matchText);
            Assert.Equal(1, prompts);

            // Second call on same leased window should NOT re-prompt and should detect stall after 3 identical reads
            backend.StallMode = true;
            var stallRes = await srv.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "repeat_until",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = 555,
                        ["keys"] = new JsonArray("down", "right"),
                        ["query"] = "Score",
                        ["until_number_gte"] = 500,
                        ["max_rounds"] = 6
                    }
                }
            }, CancellationToken.None);

            var stallText = stallRes!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("status=stalled", stallText);
            Assert.Equal(1, prompts);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
