using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Memory;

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

    private const string OperationalRules =
        "[Desktop Pilot Harness — Adaptive UIA-First, Tactical Planning, Verify, Recover, Learn]\n" +
        "Available `desktop-pilot` tools ONLY: `windows`, `window`, `launch`, `look`, `act`, `key_burst`, `repeat_until`, `memory_read`, `memory_save`, `screen_write`, `screen_clear`, `pilot_cursor`.\n" +
        "1. PLAN FIRST & CHOOSE OBSERVATION MODE: Check `[Relevant App Memory]` or call `memory_read(app)` for unfamiliar apps, then pick the fastest observation mode for the task:\n" +
        "   - **UIA-ONLY (Default, Fastest ~100ms, 0 screenshots):** Use `look(show=\"elements\", max_elements=60)` (with `query=\"...\"`, `within=N`, `show=\"text\"`, or `show=\"table\"`) for ALL web search results, links, buttons, forms, settings, and DOM/UIA board games (2048, chess, Wordle, etc. where tiles/pieces/scores appear in UIA). NEVER take screenshots when UIA already exposes the links, text, or board!\n" +
        "   - **HYBRID / SCREENSHOT (`show=\"both\"`) ONLY WHEN NEEDED:** Escalate to `look(show=\"both\")` + `target:\"x,y\"` (with exact `screenshotId`) ONLY when UIA returns empty/unhelpful nodes (e.g., raw `<canvas>`/WebGL games with no DOM tiles, video timelines, icon-only toolbars).\n" +
        "2. ZERO-WASTE NAVIGATION: For web searches, call `launch(app=\"brave\", args=\"https://www.google.com/search?q=...\", then=\"elements\", wait_s=2)` directly (`launch.args` must be a single string) and click the target link from UIA immediately — skip extra `windows` or screenshot calls when `hwnd`/elements are already known. For Windows Settings use `launch(app=\"ms-settings:...\")`; for taskbar icons use `look(window=\"taskbar\")`.\n" +
        "3. TACTICAL SHORT BURSTS vs LONG BURSTS:\n" +
        "   - **Strategy / Board / Puzzle Games (2048, Chess, etc.):** NEVER fire 10–16 blind keys at once! Send **1–3 tactical moves** via `key_burst(window=hwnd, keys=[...], observe_after=true, within=boardIdx)` so you immediately receive the updated UIA board in the SAME tool response (zero extra `look` round-trip) and keep your mental board state accurate every turn without boxing yourself in.\n" +
        "   - **Repetitive Scrolling / Grinding:** Reserve longer `key_burst` (6–12 keys) or `repeat_until(window=hwnd, keys=[...], query=\"Score\", until_number_gte=100)` ONLY for scrolling or predictable repetitive navigation. For `act`, pass `observation` and `expect` with `then=\"changes\"`.\n" +
        "4. ON-SCREEN WRITING & GHOST CURSOR (SKYDIVE MODE): Whenever the user asks you to write/type/show/explain anything on the screen, change text color/size/background, or communicate directly on-screen, call `screen_write(text, text_color, bg_color, font_size, style, position, typewriter, duration_ms, title)` (`style=\"pill\"` for bold short banners like \"Yes, I can hear you\", `style=\"card\"` for multi-line script/step explanations). Use `pilot_cursor(action=\"move\"|\"point\"|\"circle\"|\"click\"|\"hide\", x, y, target, label, color)` to visibly move your ghost mouse cursor to point at anything on screen even without calling `act`. Use `screen_clear` to remove on-screen text when done or asked.\n" +
        "5. FOREGROUND HAND-OFF: If `act` returns `handOff.ask`, explain concisely and retry with `foreground=true` (user approval gate will prompt).\n" +
        "6. VERIFY & RECOVER: Seeing text in an input is NOT proof a search/action ran. Re-`look` to confirm real outcome (results loaded, text read back, window state changed). On `~`/`✗`, re-`look` and adapt tactic (max 2 retries before explaining).\n" +
        "7. LEARN: After solving a non-obvious workflow or error recovery, save a concise rule via `memory_save(app, workflow, body, provenance=\"verified_pc\")`.\n" +
        "8. NEVER use `run_command`/`Stop-Process` for GUI apps; only use non-pilot tools when explicitly asked for file/web research.";
    private readonly string _agyPath;
    private readonly string _workspaceDir;
    private readonly AppMemoryStore _memory;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readLoop;
    private long _nextId = 1;

    public string? SessionId { get; private set; }
    public string ActiveModel { get; private set; } = DefaultModel;
    public bool IsRunning => _process is { HasExited: false };
    public bool IsSensitiveMode { get; set; }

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

        var psi = new ProcessStartInfo
        {
            FileName = _agyPath,
            Arguments = "acp --process-per-session --include-default-customizations=false",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            WorkingDirectory = _workspaceDir
        };

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch agy.exe acp.");
        _stdin = _process.StandardInput;
        _readLoop = Task.Run(() => ReadLoopAsync(_process.StandardOutput, ct), ct);
        _ = Task.Run(async () =>
        {
            while (!_process.StandardError.EndOfStream)
                await _process.StandardError.ReadLineAsync();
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

    public async Task<(string StopReason, AcpUsage? Usage)> SendPromptAsync(string userPrompt, string? appHint = null, CancellationToken ct = default)
    {
        if (SessionId is null) throw new InvalidOperationException("ACP session not started.");

        var fullPrompt = userPrompt;
        if (!_rulesSent)
        {
            var rules = IsSensitiveMode
                ? $"{OperationalRules}\n\n[Sensitive Session Active — Scoped Privacy Mode]\n" +
                  "You are restricted to a single user-approved window region. Outside windows, tabs, sidebars, and unapproved regions are hidden. " +
                  "Redacted values appear as stable placeholders like [PHONE_1], [EMAIL_1], [URL_1], [TERM_1]. " +
                  "Do not attempt shortcuts or actions outside the scope; if you need a wider area, explain what region you need so the user can approve scope expansion."
                : OperationalRules;
            fullPrompt = $"{rules}\n\n[User Request]\n{userPrompt}";
            _rulesSent = true;
        }
        if (!IsSensitiveMode)
        {
            appHint ??= _memory.DetectAppHint(userPrompt);
            if (!string.IsNullOrWhiteSpace(appHint))
            {
                var mem = _memory.RetrieveRelevantSections(appHint, userPrompt);
                if (!string.IsNullOrWhiteSpace(mem))
                    fullPrompt = $"{fullPrompt}\n\n[Relevant App Memory ({appHint})]\n{mem}";
            }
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
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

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

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken ct)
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
                    if (_pending.TryRemove(rid, out var tcs))
                        tcs.TrySetResult(msg);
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
            bool isPilotMcp = title is "MCP Tool windows" or "MCP Tool window" or "MCP Tool look" or "MCP Tool act" or "MCP Tool launch" or "MCP Tool memory_read" or "MCP Tool memory_save" or "MCP Tool key_burst" or "MCP Tool repeat_until";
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
        _process?.Dispose();
        _process = null;
        _stdin = null;
        SessionId = null;
    }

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
