using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.Core.Acp;

public sealed record AcpUsage(long InputTokens, long CachedReadTokens, long OutputTokens, long ThoughtTokens, long TotalTokens);

public sealed record AcpPermissionRequest(
    string RequestId,
    string Title,
    string Kind,
    IReadOnlyList<(string OptionId, string Label)> Options,
    TaskCompletionSource<string> Decision);

public sealed class AcpSessionClient : IAsyncDisposable
{
    public static string DefaultAgyPath => ResolveDefaultAgyPath();
    public const string DefaultModel = "gemini-4-hydrogen-medium";

    public static string ResolveDefaultAgyPath()
    {
        var envPath = Environment.GetEnvironmentVariable("AGY_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        var profilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "bin", "agy.exe");
        if (File.Exists(profilePath))
            return profilePath;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var candidate in new[] { "agy.exe", "agy.cmd" })
            {
                try
                {
                    var full = Path.Combine(dir, candidate);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }

        return profilePath;
    }

    private bool _rulesSent;
    private string? _lastBridgeExePath;
    private int _lastBridgePort;
    private string? _lastBridgeToken;

    public const string OperationalRules =
        "[Desktop Pilot Harness — Adaptive UIA-First, General Batching, Autonomous Flow]\n" +
        "Tools ONLY: `windows`, `window`, `launch`, `look`, `act`, `key_burst`, `repeat_until`, `memory_read`, `memory_save`, `screen_write`, `screen_clear`, `pilot_cursor`, `speak`.\n" +
        "1. OBSERVATION & EXACT PIXEL CALIBRATION: Default to UIA-only (`look(show=\"elements\", max_elements=60)` with `query`/`within`/`show=\"text\"`). ALWAYS check `[EXACT_RECTS]` when present — it gives exact screen-pixel `[x,y,w,h]` & `center=x,y` for large boards/canvases (e.g. an 8×8 board with `rect=[406,182,783,781]` has square size `783/8 = 97.9px`, so col `c` (0..7) row `r` (0..7 from top) is EXACTLY `x = 406 + (c+0.5)*97.9`, `y = 182 + (r+0.5)*97.6`!) AND prominent buttons (`Play`, `Start`, `Choose`). Escalate to `look(show=\"both\")` + `target:\"x,y\"` ONLY when UIA lacks targets. Every stamped 100px coordinate grid & centered 200px `(x,y)` intersection labels use unified screen pixels, and post-click screenshots draw a magenta `CLICK(x,y)` crosshair at your previous click — if `screenChanged=false` or the magenta crosshair missed the target, immediately shift by the visible pixel delta!\n" +
        "2. GENERAL MULTI-STEP BATCHING, TRIGGERS & SCROLLING (ANY APP/WEB/GAME): Batch predictable UI steps in ONE `act(steps=[...], settle_ms=900, then=\"changes\"|\"text\"|\"elements\"|\"both\")` call (on `<canvas>`/visual boards use `then=\"both\"` or `then=\"text\"` to avoid an extra `look`). For fast coordinate mouse bursts on a foreground window, use `pace=\"burst\", foreground=true`: supports `click`, `double_click`, `right_click`, `drag(from,to)`, `scroll(target,scrollY)`, `wait(ms)` (e.g. click sequence + `{\"kind\":\"wait\",\"ms\":250}` + click Continue in ONE burst), and local zero-LLM `wait_change` (`{\"kind\":\"wait_change\",\"target\":\"x,y\",\"expect_color\":\"green\"|\"red\"|\"#RRGGBB\",\"timeout_ms\":10000}` or `color_diff` for ~25ms reaction-speed clicks without cloud polling!). Use `pace_ms=15–25` for independent rapid clicks and `pace_ms=80–120` for stateful select->destination web clicks (chess, menus); Smart Stop aborts on focus loss, user mouse takeover, or `ESC×2` and returns `{executedSteps, failedStepIndex, reason, screenChanged, uiaAfter}`. If a needed item/category is below the fold or covered by a sticky bar, SCROLL the scrollable container with `act(steps=[{\"kind\":\"scroll\",\"target\":\"x,y\",\"scrollY\":6}], foreground=true)` instead of clicking a hidden/covered item. Skip `windows` if `hwnd` is already known.\n" +
        "3. ADAPTIVE KEY BURSTS (BRAIN-DECIDED): Choose burst size dynamically in `key_burst(window, keys, observe_after=true, stop_on_stall=true, within=...)` — larger bursts (8–16) when open/empty or scrolling, medium (4–6) mid-task, small (1–3) when tight/crowded. Use `repeat_until` for goal loops.\n" +
        "4. CONTINUOUS EXECUTION, PAYWALLS & OBSTACLE RECOVERY: When the user asks to keep going until a task/game ends (e.g. 'play until win/lose', 'don't stop'), keep looping until completion without pausing to ask permission — the user can press ESC×2 anytime. If an unexpected paywall / free-trial / locked-item popup appears (e.g. a locked Chess.com bot), dismissing the popup does NOT unlock it — you MUST actively pick a different, unlocked/free option (verify no lock icon remains and confirm the game/action actually started before sending gameplay moves). If blocked by a missing prerequisite/plugin/add-on (e.g. an uninstalled Blender add-on or missing component), do NOT dead-stop passively — provide concise direct install steps or offer to open the official download/docs URL with user consent.\n" +
        "5. FOREGROUND HAND-OFF (NEVER ASK 'SAY YES' IN CHAT): If a tool returns `handOff.ask`, NEVER repeat Nexus's 'Say yes...' prompt in chat — immediately retry the tool call with `foreground=true` so DesktopPilot's native Approval Banner (or Auto-Allow) handles consent cleanly.\n" +
        "6. NO REDUNDANT LOOKS: When `act`, `launch`, or `key_burst(observe_after=true)` already returned updated UIA (`[UIA_AFTER]`), act directly on it without an extra `look`.\n" +
        "7. SKYDIVE OVERLAY: Use `screen_write` (supports `top_left`, `top_right`, `bottom_left`, `bottom_right`, `upper_center`, `center`, `top`, `bottom`; each call automatically replaces the previous box) and `pilot_cursor`; `screen_clear` to clear. Never use `run_command`/`Stop-Process` for GUI apps.\n" +
        "8. TIME-AWARE / CLOCK PRESSURE: When a task or game has a visible timer/countdown (e.g. Rapid/Blitz chess, timed quiz/form), watch the remaining clock on every observation. Under clock pressure (or <3 min remaining), keep thinking ultra-brief, use short `settle_ms` (600–800 ms, never 2000+ ms), skip extra `screen_write` / narration unless explicitly requested, and prioritize fast, verified single-call actions.\n" +
        "9. CANVAS & DRAWING APPS (Paint, Figma, editors): Always visually verify after Undo or Clear — one `ctrl+z` only undoes ONE stroke (repeat `ctrl+z` or use `ctrl+a` + `Delete` until clean). Selecting/clearing (`ctrl+a` or Select tool) leaves the Select tool active — ALWAYS re-select the Brush/Pencil/Shape tool before dragging to draw. Check for leftover strokes before starting a new drawing. If asked to draw an unfamiliar character or object (e.g. Krabby Patty, logo), briefly check a visual reference online first if unsure how it looks.\n" +
        "10. LIVE USER STEERING & PRIORITY DETOURS: If any tool response includes `[LIVE_USER_STEERING]`, immediately apply the user's live adjustment (e.g. stop writing move explanations, start showing explanations in a box, speed up) WITHOUT restarting the current task from scratch. If it includes `[PRIORITY_DETOUR_AND_RESUME]`, pause your current task, complete the urgent side-task first (e.g. check email/calendar), and immediately return to resume the paused task where you left off.\n" +
        "11. LIVE VOICE COMPANION (`speak` TOOL): Whenever `[Voice Output Active]` is set OR the user asks you to talk/explain while working (e.g. 'قولي وأنت بتلعب', 'explain while playing'), call `speak(text)` LIVE during execution (non-blocking, returns immediately): (a) call `speak` right at the START with a short 1-sentence acknowledgment (e.g. 'حاضر، هفتح الشطرنج وأشرحلك كل نقلة وأنا بلعب.') alongside your first tool call, and (b) call `speak` live with each move/milestone explaining why you did it — NEVER stay silent and dump all explanations only after the task ends! Keep your final chat reply brief so you don't repeat what you already spoke live.";
    private readonly string _agyPath;
    private readonly string _workspaceDir;
    private readonly AppMemoryStore _memory;
    private readonly ConcurrentDictionary<long, (long ProcessGeneration, TaskCompletionSource<JsonObject> Tcs)> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readLoop;
    private long _nextId = 1;
    private long _processGeneration;

    public string? SessionId { get; private set; }
    public string ActiveModel { get; private set; } = DefaultModel;
    public bool IsRunning => _process is { HasExited: false };
    public bool IsSensitiveMode { get; set; }
    public bool UseMinimalCustomAgent { get; set; }

    public const string CustomAgentName = "desktop-pilot";
    private const string CustomAgentMarkdown =
        "---\n" +
        "name: desktop-pilot\n" +
        "description: Fast Windows UIA-first desktop automation agent\n" +
        "mainAgent: true\n" +
        "subagent: false\n" +
        "tools: []\n" +
        "inheritCustomizations: false\n" +
        "excludeDefaultComponents: true\n" +
        "---\n" +
        "You control Windows strictly through the provided desktop-pilot MCP tools. Act directly and concisely; when Voice Output is active or the user asks you to speak while working, call speak(text) live as you start and act.\n";

    public string EnsureIsolatedCustomAgentFile()
    {
        var agentsDir = Path.Combine(_workspaceDir, ".agents", "agents");
        Directory.CreateDirectory(agentsDir);
        var filePath = Path.Combine(agentsDir, $"{CustomAgentName}.md");
        File.WriteAllText(filePath, CustomAgentMarkdown, new UTF8Encoding(false));
        return filePath;
    }

    public string BuildAcpArguments() =>
        UseMinimalCustomAgent
            ? $"acp --process-per-session --include-default-customizations=false --agent {CustomAgentName}"
            : "acp --process-per-session --include-default-customizations=false";

    public event Action<string>? TextChunkReceived;
    public event Action<string>? ThoughtChunkReceived;
    public event Action<string>? ToolCallReceived;
    public event Action<AcpPermissionRequest>? PermissionRequested;

    public AcpSessionClient(string? agyPath = null, string? workspaceDir = null, AppMemoryStore? memory = null)
    {
        _agyPath = agyPath ?? DefaultAgyPath;
        _workspaceDir = workspaceDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "acp-workspace");
        _memory = memory ?? new AppMemoryStore();
        Directory.CreateDirectory(_workspaceDir);
    }

    public async Task StartAsync(string bridgeExePath, int bridgePort, string bridgeToken, CancellationToken ct = default)
    {
        if (!File.Exists(_agyPath))
            throw new FileNotFoundException($"Antigravity CLI not found at '{_agyPath}'.");

        _lastBridgeExePath = bridgeExePath;
        _lastBridgePort = bridgePort;
        _lastBridgeToken = bridgeToken;

        if (UseMinimalCustomAgent)
            EnsureIsolatedCustomAgentFile();

        var psi = new ProcessStartInfo
        {
            FileName = _agyPath,
            Arguments = BuildAcpArguments(),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            WorkingDirectory = _workspaceDir
        };

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch agy.exe acp.");
        _process = proc;
        _stdin = proc.StandardInput;
        var stdoutReader = proc.StandardOutput;
        var stderrReader = proc.StandardError;
        var procGen = Interlocked.Increment(ref _processGeneration);
        _readLoop = Task.Run(() => ReadLoopAsync(stdoutReader, procGen, ct), ct);
        _ = Task.Run(async () =>
        {
            while (!stderrReader.EndOfStream)
                await stderrReader.ReadLineAsync();
        });

        await CallAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "AntigravityDesktopPilot", ["version"] = "0.1.0" }
        }, ct);

        var sessResp = await CallAsync("session/new", new JsonObject
        {
            ["cwd"] = _workspaceDir,
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["name"] = "desktop-pilot",
                ["command"] = bridgeExePath,
                ["args"] = new JsonArray(bridgePort.ToString()),
                ["env"] = new JsonArray(new JsonObject
                {
                    ["name"] = "PILOT_BRIDGE_TOKEN",
                    ["value"] = bridgeToken
                })
            })
        }, ct);

        SessionId = sessResp["result"]?["sessionId"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"session/new failed: {sessResp}");

        await SetModelAsync(DefaultModel, ct);
    }

    public async Task ResetSessionAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_lastBridgeExePath) || string.IsNullOrWhiteSpace(_lastBridgeToken))
            throw new InvalidOperationException("Cannot reset ACP session before initial StartAsync.");

        if (!IsRunning)
        {
            await DisposeProcessOnlyAsync();
            _rulesSent = false;
            await StartAsync(_lastBridgeExePath, _lastBridgePort, _lastBridgeToken, ct);
            return;
        }

        var desiredModel = ActiveModel;
        var sessResp = await CallAsync("session/new", new JsonObject
        {
            ["cwd"] = _workspaceDir,
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["name"] = "desktop-pilot",
                ["command"] = _lastBridgeExePath,
                ["args"] = new JsonArray(_lastBridgePort.ToString()),
                ["env"] = new JsonArray(new JsonObject
                {
                    ["name"] = "PILOT_BRIDGE_TOKEN",
                    ["value"] = _lastBridgeToken
                })
            })
        }, ct);

        SessionId = sessResp["result"]?["sessionId"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"session/new reset failed: {sessResp}");
        _rulesSent = false;
        await SetModelAsync(desiredModel, ct);
    }

    public async Task SetModelAsync(string modelId, CancellationToken ct = default)
    {
        if (SessionId is null) return;
        var resp = await CallAsync("session/set_model", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["modelId"] = modelId
        }, ct);
        if (resp["error"] is null)
            ActiveModel = modelId;
    }

    public (string? AppHint, string? MemoryBlock) ResolveMemoryContext(string userPrompt, string? appHint = null, string? activeProcessName = null)
    {
        if (IsSensitiveMode) return (null, null);
        var resolvedHint = string.IsNullOrWhiteSpace(appHint)
            ? _memory.DetectAppHint(userPrompt, activeProcessName)
            : appHint;
        if (string.IsNullOrWhiteSpace(resolvedHint)) return (null, null);
        var mem = _memory.RetrieveRelevantSections(resolvedHint, userPrompt);
        return (resolvedHint, string.IsNullOrWhiteSpace(mem) ? null : mem);
    }

    public static bool PromptRequestsLiveSpeech(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        var p = prompt.ToLowerInvariant();
        return p.Contains("قولي", StringComparison.Ordinal) ||
               p.Contains("قول لي", StringComparison.Ordinal) ||
               p.Contains("كلمني", StringComparison.Ordinal) ||
               p.Contains("اشرحلي", StringComparison.Ordinal) ||
               p.Contains("اشرح لي", StringComparison.Ordinal) ||
               p.Contains("احكيلي", StringComparison.Ordinal) ||
               p.Contains("بصوت", StringComparison.Ordinal) ||
               p.Contains("اتكلم", StringComparison.Ordinal) ||
               p.Contains("explain while", StringComparison.Ordinal) ||
               p.Contains("tell me why", StringComparison.Ordinal) ||
               p.Contains("talk to me", StringComparison.Ordinal) ||
               p.Contains("narrate", StringComparison.Ordinal) ||
               p.Contains("speak", StringComparison.Ordinal);
    }

    public static string? BuildVoiceReplyHint(string replyLanguage, string ttsStyle, bool voiceOutputActive)
    {
        if (!voiceOutputActive) return null;
        var langRule = VoiceModelCatalog.NormalizeTtsReplyLanguage(replyLanguage) switch
        {
            VoiceModelCatalog.TtsReplyArabic => "Reply in natural Egyptian Arabic.",
            VoiceModelCatalog.TtsReplyEnglish => "Reply in clear, natural English.",
            _ => "Reply in the same language the user spoke (Egyptian Arabic or English)."
        };
        var styleRule = VoiceModelCatalog.NormalizeTtsStyle(ttsStyle) switch
        {
            VoiceModelCatalog.TtsStyleNarrate => "Use the `speak(text)` tool live at the start and briefly narrate key actions/moves in 1 short sentence as you go.",
            VoiceModelCatalog.TtsStyleFull => "Use `speak(text)` live as you start and work, plus give a complete spoken explanation.",
            _ => "Call `speak(text)` RIGHT AT THE START (1 short natural acknowledgment) and live during steps whenever the user asks you to explain/talk while acting; keep the final reply crisp (1–2 natural sentences) unless the user asks for details."
        };
        return $"[Voice Output Active: {langRule} {styleRule}]";
    }

    public async Task<(string StopReason, AcpUsage? Usage)> SendPromptAsync(
        string userPrompt,
        string? appHint = null,
        CancellationToken ct = default,
        string? activeProcessName = null,
        string? voiceReplyHint = null)
    {
        if (SessionId is null) throw new InvalidOperationException("ACP session not started.");

        var fullPrompt = string.IsNullOrWhiteSpace(voiceReplyHint)
            ? userPrompt
            : $"{voiceReplyHint}\n{userPrompt}";
        if (!_rulesSent)
        {
            var rules = IsSensitiveMode
                ? $"{OperationalRules}\n\n[Sensitive Session Active — Scoped Privacy Mode]\n" +
                  "You are restricted to a single user-approved window region. Outside windows, tabs, sidebars, and unapproved regions are hidden. " +
                  "Redacted values appear as stable placeholders like [PHONE_1], [EMAIL_1], [URL_1], [TERM_1]. " +
                  "Do not attempt shortcuts or actions outside the scope; if you need a wider area, explain what region you need so the user can approve scope expansion."
                : OperationalRules;
            fullPrompt = $"{rules}\n\n[User Request]\n{fullPrompt}";
            _rulesSent = true;
        }
        if (!IsSensitiveMode)
        {
            var (resolvedHint, mem) = ResolveMemoryContext(userPrompt, appHint, activeProcessName);
            if (!string.IsNullOrWhiteSpace(resolvedHint) && !string.IsNullOrWhiteSpace(mem))
                fullPrompt = $"{fullPrompt}\n\n[Relevant App Memory ({resolvedHint})]\n{mem}";
        }

        var resp = await CallAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["prompt"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = fullPrompt
            })
        }, ct);

        var result = resp["result"] as JsonObject;
        var stopReason = result?["stopReason"]?.GetValue<string?>() ?? "unknown";
        AcpUsage? usage = null;
        if (result?["usage"] is JsonObject u)
        {
            usage = new AcpUsage(
                u["inputTokens"]?.GetValue<long>() ?? 0,
                u["cachedReadTokens"]?.GetValue<long>() ?? 0,
                u["outputTokens"]?.GetValue<long>() ?? 0,
                u["thoughtTokens"]?.GetValue<long>() ?? 0,
                u["totalTokens"]?.GetValue<long>() ?? 0);
        }
        return (stopReason, usage);
    }

    public async Task CancelAsync()
    {
        if (SessionId is null || _stdin is null) return;
        var notif = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/cancel",
            ["params"] = new JsonObject { ["sessionId"] = SessionId }
        };
        await WriteLineThreadSafeAsync(notif.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
    }

    private async Task<JsonObject> CallAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var procGen = Volatile.Read(ref _processGeneration);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = (procGen, tcs);

        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params
        };

        await WriteLineThreadSafeAsync(req.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), ct);

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task;
    }

    private async Task ReadLoopAsync(StreamReader reader, long processGeneration, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Audit.DiagnosticErrorLogger.Shared.Log("AcpReadLoop.ReadLine", ex);
                    break;
                }

                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    var msg = JsonNode.Parse(line) as JsonObject;
                    if (msg is null) continue;

                    if (msg["method"] is null && msg["id"] is JsonValue idVal && idVal.TryGetValue<long>(out var rid))
                    {
                        if (_pending.TryRemove(rid, out var entry))
                            entry.Tcs.TrySetResult(msg);
                        continue;
                    }

                    if (msg["method"] is not null && msg["id"] is not null)
                    {
                        _ = HandleServerRequestAsync(msg);
                        continue;
                    }

                    if (msg["method"]?.GetValue<string>() == "session/update")
                    {
                        var upd = msg["params"]?["update"] as JsonObject;
                        var kind = upd?["sessionUpdate"]?.GetValue<string?>();
                        if (kind == "agent_message_chunk")
                        {
                            var text = upd?["content"]?["text"]?.GetValue<string?>();
                            if (!string.IsNullOrEmpty(text)) SafeInvoke(TextChunkReceived, text, "TextChunkReceived");
                        }
                        else if (kind == "agent_thought_chunk")
                        {
                            var text = upd?["content"]?["text"]?.GetValue<string?>();
                            if (!string.IsNullOrEmpty(text)) SafeInvoke(ThoughtChunkReceived, text, "ThoughtChunkReceived");
                        }
                        else if (kind == "tool_call")
                        {
                            var title = upd?["title"]?.GetValue<string?>();
                            if (!string.IsNullOrEmpty(title)) SafeInvoke(ToolCallReceived, title, "ToolCallReceived");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Audit.DiagnosticErrorLogger.Shared.Log("AcpReadLoop.Dispatch", ex);
                }
            }
        }
        finally
        {
            FailPendingRpcForGeneration(processGeneration, "ACP process disconnected.");
        }
    }

    private void FailPendingRpcForGeneration(long processGeneration, string reason)
    {
        foreach (var kvp in _pending)
        {
            if (kvp.Value.ProcessGeneration != processGeneration)
                continue;
            if (_pending.TryRemove(new KeyValuePair<long, (long, TaskCompletionSource<JsonObject>)>(kvp.Key, kvp.Value)))
                kvp.Value.Tcs.TrySetException(new IOException(reason));
        }
    }

    private static void SafeInvoke(Action<string>? handler, string payload, string eventName)
    {
        if (handler is null) return;
        try
        {
            handler(payload);
        }
        catch (Exception ex)
        {
            Audit.DiagnosticErrorLogger.Shared.Log($"AcpEvent.{eventName}", ex);
        }
    }

    private async Task HandleServerRequestAsync(JsonObject msg)
    {
        var idNode = msg["id"]!.DeepClone();
        var method = msg["method"]?.GetValue<string?>();
        if (method != "session/request_permission")
        {
            await SendReplyAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Unsupported method" }
            });
            return;
        }

        var tc = msg["params"]?["toolCall"] as JsonObject;
        var title = tc?["title"]?.GetValue<string?>() ?? "Tool Request";
        var kind = tc?["kind"]?.GetValue<string?>() ?? "";
        var optionsList = new List<(string OptionId, string Label)>();
        if (msg["params"]?["options"] is JsonArray opts)
        {
            foreach (var o in opts)
            {
                var oid = o?["optionId"]?.GetValue<string?>();
                var lbl = o?["name"]?.GetValue<string?>() ?? oid ?? "Option";
                if (oid is not null) optionsList.Add((oid, lbl));
            }
        }

        string chosenOption;
        if (PermissionRequested is not null)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            PermissionRequested.Invoke(new AcpPermissionRequest(idNode.ToJsonString(), title, kind, optionsList, tcs));
            chosenOption = await tcs.Task;
        }
        else
        {
            // Safe default if no UI subscriber: allow only desktop-pilot MCP calls, deny everything else
            bool isPilotMcp = SafetyPolicy.IsPilotMcpToolTitle(title);
            chosenOption = optionsList.FirstOrDefault(o =>
                o.OptionId.Contains(isPilotMcp ? "allow" : "deny", StringComparison.OrdinalIgnoreCase)).OptionId
                ?? optionsList.LastOrDefault().OptionId
                ?? "deny";
        }

        await SendReplyAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["result"] = new JsonObject
            {
                ["outcome"] = new JsonObject
                {
                    ["outcome"] = "selected",
                    ["optionId"] = chosenOption
                }
            }
        });
    }

    private async Task SendReplyAsync(JsonObject reply)
    {
        await WriteLineThreadSafeAsync(reply.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
    }

    private async Task WriteLineThreadSafeAsync(string jsonLine, CancellationToken ct = default)
    {
        if (_stdin is null) return;
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stdin.WriteLineAsync(jsonLine);
            await _stdin.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask DisposeProcessOnlyAsync()
    {
        try
        {
            if (_stdin is not null) await _stdin.DisposeAsync();
        }
        catch { }

        if (_process is { HasExited: false })
        {
            try
            {
                if (!_process.WaitForExit(1500))
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
        }
        var disposingGen = Volatile.Read(ref _processGeneration);
        _process?.Dispose();
        _process = null;
        _stdin = null;
        SessionId = null;
        FailPendingRpcForGeneration(disposingGen, "ACP process disposed.");
    }

    public ValueTask InvalidateProcessAsync() => DisposeProcessOnlyAsync();

    public async ValueTask DisposeAsync()
    {
        await DisposeProcessOnlyAsync();
        _writeLock.Dispose();
    }

    public static async Task<bool> DeleteConversationAsync(
        string? sessionId,
        string? agyPath = null,
        CancellationToken ct = default)
    {
        agyPath ??= ResolveDefaultAgyPath();
        if (string.IsNullOrWhiteSpace(sessionId) || !File.Exists(agyPath)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = agyPath,
                Arguments = $"conversations clean --yes {sessionId}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
