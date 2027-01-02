using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.Core.Mcp;

public sealed record OverlayIntent(
    string Label,
    int X,
    int Y,
    int Width,
    int Height,
    string? ControlType = null,
    int StepNumber = 0,
    string Verb = "",
    CursorMood Mood = CursorMood.Acting,
    string? LiveTypedText = null);

public interface IMcpBackend
{
    Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default);
}

public sealed class NexusMcpBackend(NexusEngineHost host) : IMcpBackend
{
    public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default) =>
        host.ForwardRequestAsync(method, @params, clientIdNode, ct);
}

public enum ApprovalDecision
{
    Deny,
    AllowOnce,
    AllowForTask,
    AllowSession
}

public sealed class McpBridgeServer : IAsyncDisposable
{
    private readonly IMcpBackend _backend;
    private readonly SafetyPolicy _policy;
    private readonly AuditLogger _audit;
    private readonly AppMemoryStore _memory;
    private readonly IAppVersionDetector _versionDetector;
    private readonly IKeyBurstInjector? _keyBurstInjector;
    private readonly IMouseBurstInjector? _mouseBurstInjector;
    private readonly SensitiveSessionState? _sensitiveState;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, (int X, int Y, int W, int H)> _lastElementBounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Name, string Role)> _lastElementMeta = new(StringComparer.OrdinalIgnoreCase);
    private int _elementCacheGeneration;
    private readonly HashSet<string> _sensitiveWindowIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _foregroundLeasedWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _checkedAppVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _hwndAppNames = new();
    private readonly List<TurnToolTraceEntry> _turnTrace = new();
    private readonly Queue<string> _liveSteeringQueue = new();
    private readonly List<(int X, int Y)> _lastClickedPoints = new();
    private string? _lastTurnAppName;
    private string? _lastTurnAppVersion;
    private long? _lastActiveHwnd;
    private readonly object _stateLock = new();
    private Task? _acceptTask;
    private int _imagesUsedThisTurn;
    private int _turnStepNumber;
    private string? _lastCallKey;
    private int _consecutiveSameCalls;

    public string AuthToken { get; }
    public int Port { get; private set; }
    public volatile bool IsStopped;
    public volatile bool SessionAutoAllow;
    public bool BringLaunchedAppsToFront { get; set; }
    public int ConsecutiveClickDelayMs { get; set; } = 120;

    public event Action<OverlayIntent>? OverlayIntentRaised;
    public event Action<MouseBurstPulse>? BurstStepPulseRaised;
    public event Action<ScreenWriteCommand>? ScreenWriteRequested;
    public event Action<ScreenClearCommand>? ScreenClearRequested;
    public event Action<PilotCursorCommand>? PilotCursorRequested;
    public event Action<string, bool>? SpeakRequested;
    public Func<string, bool, CancellationToken, Task<bool>>? SpeakStartSyncAsync { get; set; }
    public event Action<bool>? SessionAutoAllowChanged;
    public event Action<int>? McpToolsListed;
    public event Action<string, long>? ToolExecutionMeasured;
    public event Action<string>? SensitiveSessionPaused;
    public event Action<string>? ScopeExpansionRequested;
    public event Action<string>? LiveSteeringDelivered;
    public Func<string, string, Task<bool>>? ConfirmIrreversibleAsync { get; set; }
    public Func<string, string, bool, Task<ApprovalDecision>>? ConfirmWithLeaseAsync { get; set; }
    public Action<long>? LaunchedWindowActivated { get; set; }
    public Func<long, (int X, int Y, int W, int H)?>? WindowRectResolver { get; set; }
    public Func<long, string?>? WindowProcessNameResolver { get; set; }
    public Func<byte[], ScopeRect, ScopeRect, byte[]?>? SensitiveImageCropper { get; set; }
    public Func<byte[], string, (byte[] Bytes, string MimeType, int Width, int Height)?>? VisionImageAnnotator { get; set; }
    public Func<byte[], string, int, int, IReadOnlyList<(int X, int Y)>?, (byte[] Bytes, string MimeType, int Width, int Height)?>? VisionImageAnnotatorWithContext { get; set; }
    public Func<int, int, (string Name, string ControlType)?>? ElementFromPointResolver { get; set; }
    public Func<long, byte[]?>? FrameThumbnailCapturer { get; set; }

    public int ElementCacheGeneration
    {
        get { lock (_stateLock) return _elementCacheGeneration; }
    }

    public int CachedElementCount
    {
        get { lock (_stateLock) return _lastElementBounds.Count; }
    }

    public void InvalidateElementCache()
    {
        lock (_stateLock)
        {
            _lastElementBounds.Clear();
            _lastElementMeta.Clear();
            _elementCacheGeneration++;
        }
    }

    public McpBridgeServer(
        IMcpBackend backend,
        SafetyPolicy policy,
        AuditLogger audit,
        AppMemoryStore? memory = null,
        IAppVersionDetector? versionDetector = null,
        IKeyBurstInjector? keyBurstInjector = null,
        SensitiveSessionState? sensitiveState = null,
        IMouseBurstInjector? mouseBurstInjector = null)
    {
        _backend = backend;
        _policy = policy;
        _audit = audit;
        _memory = memory ?? new AppMemoryStore();
        _versionDetector = versionDetector ?? new WindowsAppVersionDetector();
        _keyBurstInjector = keyBurstInjector;
        _mouseBurstInjector = mouseBurstInjector;
        _sensitiveState = sensitiveState;
        AuthToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    public bool SetSessionAutoAllow(bool enabled)
    {
        if (enabled && _sensitiveState?.IsActive == true)
            return false;
        if (SessionAutoAllow == enabled) return true;
        SessionAutoAllow = enabled;
        _audit.Log("session_auto_allow_changed", new JsonObject { ["enabled"] = enabled });
        SessionAutoAllowChanged?.Invoke(enabled);
        return true;
    }

    public void EndSensitiveSessionAndClear()
    {
        int calls = _sensitiveState?.End() ?? 0;
        SetSessionAutoAllow(false);
        lock (_stateLock)
        {
            _lastElementBounds.Clear();
            _hwndAppNames.Clear();
            _turnTrace.Clear();
            _liveSteeringQueue.Clear();
            _lastClickedPoints.Clear();
            _lastTurnAppName = null;
            _lastTurnAppVersion = null;
            _lastActiveHwnd = null;
        }
        ResetTurnState();
        if (_audit.IsSensitiveMode)
            _audit.EndSensitiveSession(calls);
    }

    public bool HasPendingLiveSteering
    {
        get { lock (_stateLock) return _liveSteeringQueue.Count > 0; }
    }

    public long? LastActiveHwnd
    {
        get { lock (_stateLock) return _lastActiveHwnd; }
    }

    public string? LastTurnAppName
    {
        get { lock (_stateLock) return _lastTurnAppName; }
    }

    public void EnqueueLiveSteering(string directive)
    {
        if (string.IsNullOrWhiteSpace(directive)) return;
        var text = directive.Trim();
        if (_sensitiveState?.ActiveScope is { } scope && scope.RedactionOptions.RedactPrompts)
            text = _sensitiveState.Redactor.Redact(text, scope.RedactionOptions);
        lock (_stateLock)
        {
            if (_liveSteeringQueue.Count < 8)
                _liveSteeringQueue.Enqueue(text);
        }
        _audit.Log("mcp_live_steering_queued", new JsonObject { ["length"] = text.Length });
    }

    public IReadOnlyList<string> DrainLiveSteering()
    {
        lock (_stateLock)
        {
            if (_liveSteeringQueue.Count == 0) return Array.Empty<string>();
            var items = _liveSteeringQueue.ToList();
            _liveSteeringQueue.Clear();
            return items;
        }
    }

    public void ResetTurnState()
    {
        lock (_stateLock)
        {
            _imagesUsedThisTurn = 0;
            _turnStepNumber = 0;
            _lastCallKey = null;
            _consecutiveSameCalls = 0;
            _foregroundLeasedWindows.Clear();
            _turnTrace.Clear();
            _liveSteeringQueue.Clear();
            _lastClickedPoints.Clear();
            _lastTurnAppName = null;
            _lastTurnAppVersion = null;
            _lastActiveHwnd = null;
        }
    }

    public (IReadOnlyList<TurnToolTraceEntry> Entries, string? DetectedApp, string? DetectedVersion) TakeTurnTraceSnapshot()
    {
        lock (_stateLock)
        {
            if (_sensitiveState?.IsActive == true)
                return (Array.Empty<TurnToolTraceEntry>(), null, null);
            return (_turnTrace.ToList(), _lastTurnAppName, _lastTurnAppVersion);
        }
    }

    public void RevokeLeases()
    {
        SetSessionAutoAllow(false);
        lock (_stateLock)
        {
            _foregroundLeasedWindows.Clear();
        }
    }

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var authLine = await reader.ReadLineAsync(ct);
                if (!ValidateAuthLine(authLine))
                {
                    _audit.Log("bridge_auth_rejected");
                    return;
                }

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var req = JsonNode.Parse(line) as JsonObject;
                    if (req is null) continue;

                    var resp = await ProcessJsonRpcAsync(req, ct);
                    if (resp is not null)
                    {
                        await writer.WriteLineAsync(resp.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audit.Log("bridge_client_error", new JsonObject { ["error"] = ex.Message });
        }
    }

    public async Task<JsonObject?> ProcessJsonRpcAsync(JsonObject req, CancellationToken ct)
    {
        var method = req["method"]?.GetValue<string>() ?? "";
        var idNode = req["id"];
        var @params = req["params"];

        if (idNode is null)
        {
            if (method == "notifications/initialized")
                return null;
            return null;
        }

        if (method == "initialize")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "desktop-pilot-bridge", ["version"] = "0.4.0" }
                }
            };
        }

        if (method == "tools/list")
        {
            var upstream = await _backend.ForwardRequestAsync("tools/list", @params, idNode, ct);
            if (upstream["result"]?["tools"] is JsonArray tools)
            {
                var filtered = new JsonArray();
                foreach (var t in tools)
                {
                    var name = t?["name"]?.GetValue<string>() ?? "";
                    if (_policy.AllowedTools.Contains(name) && t is JsonObject tObj)
                    {
                        var compactTool = (JsonObject)tObj.DeepClone();
                        compactTool.Remove("outputSchema");
                        compactTool.Remove("annotations");
                        if (name.Equals("act", StringComparison.OrdinalIgnoreCase) &&
                            compactTool["inputSchema"]?["properties"] is JsonObject actProps)
                        {
                            actProps["pace"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray("normal", "burst"),
                                ["description"] = "Pacing mode: 'normal' (default safe UIA/paced execution) or 'burst' (fast local Win32 SendInput for coordinate click/double_click/right_click/drag/scroll/wait(ms)/wait_change steps on a foreground window). In burst mode, 'wait_change' watches a screen pixel at target 'x,y' locally (<30ms latency, zero LLM round-trip) with optional expect_color ('green'|'red'|'blue'|'yellow'|'white'|'black'|'#RRGGBB'), color_diff, and timeout_ms."
                            };
                            actProps["pace_ms"] = new JsonObject
                            {
                                ["type"] = "integer",
                                ["minimum"] = 10,
                                ["maximum"] = 150,
                                ["description"] = "Inter-step delay in ms when pace='burst' (default 35, clamped 10..150; use 15-25 for independent rapid clicks and 80-120 for stateful select->destination web clicks)."
                            };
                        }
                        filtered.Add(compactTool);
                    }
                }

                if (_policy.AllowedTools.Contains("memory_read"))
                    filtered.Add(BuildMemoryReadToolSchema());
                if (_policy.AllowedTools.Contains("memory_save"))
                    filtered.Add(BuildMemorySaveToolSchema());
                if (_policy.AllowedTools.Contains("key_burst"))
                    filtered.Add(BuildKeyBurstToolSchema());
                if (_policy.AllowedTools.Contains("repeat_until"))
                    filtered.Add(BuildRepeatUntilToolSchema());
                if (_policy.AllowedTools.Contains("screen_write"))
                    filtered.Add(BuildScreenWriteToolSchema());
                if (_policy.AllowedTools.Contains("screen_clear"))
                    filtered.Add(BuildScreenClearToolSchema());
                if (_policy.AllowedTools.Contains("pilot_cursor"))
                    filtered.Add(BuildPilotCursorToolSchema());
                if (_policy.AllowedTools.Contains("speak"))
                    filtered.Add(BuildSpeakToolSchema());

                upstream["result"]!["tools"] = filtered;
                McpToolsListed?.Invoke(filtered.Count);
            }
            return upstream;
        }

        if (method == "tools/call")
        {
            if (IsStopped)
            {
                return ErrorResp(idNode, -32000, "Emergency Stop is active. Reset stop state before continuing.");
            }

            var tname = @params?["name"]?.GetValue<string>() ?? "";
            var targs = @params?["arguments"] as JsonObject;
            string actPace = "normal";
            int actPaceMs = 35;
            if (tname.Equals("act", StringComparison.OrdinalIgnoreCase) && targs is not null)
            {
                actPace = (targs["pace"]?.GetValue<string?>() ?? "normal").Trim().ToLowerInvariant();
                actPaceMs = Math.Clamp(targs["pace_ms"]?.GetValue<int?>() ?? 35, 10, 150);
                // Strip bridge-only pacing properties so NexusWindows ("additionalProperties": false) never rejects them
                targs.Remove("pace");
                targs.Remove("pace_ms");
                NormalizeActArguments(targs);
            }

            if ((tname.Equals("look", StringComparison.OrdinalIgnoreCase) ||
                 tname.Equals("act", StringComparison.OrdinalIgnoreCase) ||
                 tname.Equals("window", StringComparison.OrdinalIgnoreCase) ||
                 tname.Equals("key_burst", StringComparison.OrdinalIgnoreCase) ||
                 tname.Equals("repeat_until", StringComparison.OrdinalIgnoreCase)) &&
                IsTargetingSensitiveWindow(targs))
            {
                _audit.Log("mcp_sensitive_window_blocked", new JsonObject { ["tool"] = tname });
                return ErrorResp(idNode, -32601, "Target window is protected (password manager / credential / financial surface).");
            }

            int imagesUsed;
            lock (_stateLock) imagesUsed = _imagesUsedThisTurn;

            var sensitiveScope = _sensitiveState?.ActiveScope;
            ToolValidationResult check;
            if (sensitiveScope is not null)
            {
                _sensitiveState!.IncrementToolCalls();
                check = _policy.ValidateSensitiveToolCall(tname, targs, sensitiveScope, imagesUsed);
            }
            else
            {
                check = _policy.ValidateToolCall(tname, targs, imagesUsed);
            }

            if (!check.Allowed)
            {
                _audit.Log("mcp_tool_blocked", new JsonObject { ["tool"] = tname, ["reason"] = check.BlockReason });
                return ErrorResp(idNode, -32601, check.BlockReason ?? "Blocked by SafetyPolicy.");
            }

            if (sensitiveScope is not null)
            {
                if (tname.Equals("windows", StringComparison.OrdinalIgnoreCase))
                {
                    var scopedWin = new JsonObject
                    {
                        ["id"] = sensitiveScope.Hwnd,
                        ["hwnd"] = sensitiveScope.Hwnd,
                        ["app"] = "scoped",
                        ["title"] = "Scoped window",
                        ["process"] = "scoped"
                    };
                    var arr = new JsonArray(scopedWin);
                    return new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idNode.DeepClone(),
                        ["result"] = new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = new JsonObject { ["windows"] = arr.DeepClone() }.ToJsonString()
                            })
                        }
                    };
                }

                if (tname.Equals("look", StringComparison.OrdinalIgnoreCase) ||
                    tname.Equals("act", StringComparison.OrdinalIgnoreCase) ||
                    tname.Equals("window", StringComparison.OrdinalIgnoreCase))
                {
                    if (sensitiveScope.IsPaused)
                        return ErrorResp(idNode, -32011, $"Sensitive Session paused: {sensitiveScope.PauseReason ?? "Scope integrity check required."}");

                    if (WindowRectResolver is not null)
                    {
                        var curRect = WindowRectResolver(sensitiveScope.Hwnd);
                        if (curRect is null)
                        {
                            _sensitiveState!.Pause("Scoped window is no longer available.");
                            SensitiveSessionPaused?.Invoke("Scoped window closed or became unavailable.");
                            return ErrorResp(idNode, -32011, "Sensitive Session paused: scoped window is no longer available.");
                        }
                        _sensitiveState!.RecomputeForWindowMove(new ScopeRect(curRect.Value.X, curRect.Value.Y, curRect.Value.W, curRect.Value.H));
                    }

                    targs ??= new JsonObject();
                    if (@params is JsonObject pObj) pObj["arguments"] = targs;

                    if (tname.Equals("window", StringComparison.OrdinalIgnoreCase))
                    {
                        targs["hwnd"] = sensitiveScope.Hwnd;
                        targs.Remove("window");
                    }
                    else
                    {
                        targs["window"] = sensitiveScope.Hwnd;
                        targs.Remove("hwnd");
                    }

                    if (tname.Equals("look", StringComparison.OrdinalIgnoreCase))
                    {
                        var showMode = targs["show"]?.GetValue<string?>();
                        if (string.IsNullOrWhiteSpace(showMode) || showMode.Equals("auto", StringComparison.OrdinalIgnoreCase))
                            targs["show"] = "elements";
                        if (sensitiveScope.RootElementIndex.HasValue && targs["within"] is null)
                            targs["within"] = sensitiveScope.RootElementIndex.Value;
                    }
                    else if (tname.Equals("act", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ValidateActStepsInScope(targs, sensitiveScope, out var expandDesc))
                        {
                            ScopeExpansionRequested?.Invoke(expandDesc);
                            return ErrorResp(idNode, -32010, $"scope_expansion_required: {expandDesc}");
                        }
                        if (!sensitiveScope.AllowImages)
                        {
                            var thenMode = targs["then"]?.GetValue<string?>();
                            if (string.Equals(thenMode, "image", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(thenMode, "both", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(thenMode, "auto", StringComparison.OrdinalIgnoreCase))
                            {
                                targs["then"] = "elements";
                            }
                        }
                    }
                }
            }

            if (tname.Equals("act", StringComparison.OrdinalIgnoreCase) ||
                tname.Equals("launch", StringComparison.OrdinalIgnoreCase) ||
                tname.Equals("window", StringComparison.OrdinalIgnoreCase))
            {
                var fp = $"{tname.ToLowerInvariant()}:{targs?.ToJsonString() ?? "{}"}";
                bool loopTriggered = false;
                lock (_stateLock)
                {
                    if (_lastCallKey == fp)
                    {
                        _consecutiveSameCalls++;
                        if (_consecutiveSameCalls >= 3)
                            loopTriggered = true;
                    }
                    else
                    {
                        _lastCallKey = fp;
                        _consecutiveSameCalls = 1;
                    }
                }
                if (loopTriggered)
                {
                    _audit.Log("mcp_loop_guard_triggered", new JsonObject { ["tool"] = tname });
                    return ErrorResp(idNode, -32002,
                        "Harness loop guard: identical call repeated 3 times without re-observing. Call look(show=\"elements\") or try a different tactic/shortcut/visual fallback.");
                }
            }
            else if (tname.Equals("look", StringComparison.OrdinalIgnoreCase) ||
                     tname.Equals("windows", StringComparison.OrdinalIgnoreCase))
            {
                lock (_stateLock)
                {
                    _lastCallKey = null;
                    _consecutiveSameCalls = 0;
                }
            }

            if (check.RequiresConfirmation)
            {
                var winKey = (targs?["hwnd"]?.ToJsonString() ?? targs?["window"]?.ToJsonString() ?? "").Trim('"');
                bool canLease = check.IsForegroundOnlyConfirmation && !string.IsNullOrEmpty(winKey);
                bool hasLease = false;
                if (canLease)
                {
                    lock (_stateLock) hasLease = _foregroundLeasedWindows.Contains(winKey);
                }

                if (SessionAutoAllow && sensitiveScope is null)
                {
                    _audit.Log("mcp_tool_auto_allowed", new JsonObject { ["tool"] = tname, ["reason"] = check.ConfirmationReason });
                }
                else if (hasLease)
                {
                    _audit.Log("mcp_foreground_lease_used", new JsonObject { ["tool"] = tname, ["window"] = winKey });
                }
                else
                {
                    ApprovalDecision decision;
                    if (ConfirmWithLeaseAsync is not null)
                    {
                        decision = await ConfirmWithLeaseAsync(tname, check.ConfirmationReason ?? "Irreversible action", canLease);
                    }
                    else
                    {
                        bool ok = ConfirmIrreversibleAsync is not null &&
                                  await ConfirmIrreversibleAsync(tname, check.ConfirmationReason ?? "Irreversible action");
                        decision = ok ? ApprovalDecision.AllowOnce : ApprovalDecision.Deny;
                    }

                    if (decision == ApprovalDecision.AllowSession && sensitiveScope is null)
                    {
                        SetSessionAutoAllow(true);
                        _audit.Log("mcp_tool_auto_allowed", new JsonObject { ["tool"] = tname, ["reason"] = check.ConfirmationReason });
                    }
                    else if (decision == ApprovalDecision.AllowForTask && canLease)
                    {
                        lock (_stateLock) _foregroundLeasedWindows.Add(winKey);
                        _audit.Log("mcp_foreground_lease_granted", new JsonObject { ["tool"] = tname, ["window"] = winKey });
                    }
                    else if (decision == ApprovalDecision.Deny)
                    {
                        _audit.Log("mcp_tool_denied_by_user", new JsonObject { ["tool"] = tname, ["reason"] = check.ConfirmationReason });
                        return ErrorResp(idNode, -32001, $"Action denied by user confirmation gate ({check.ConfirmationReason}).");
                    }
                }
            }

            if (tname.Equals("memory_read", StringComparison.OrdinalIgnoreCase))
            {
                var app = targs?["app"]?.GetValue<string?>() ?? "";
                var query = targs?["query"]?.GetValue<string?>() ?? "";
                var text = _memory.RetrieveRelevantSections(app, query);
                _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "memory_read", ["app"] = app });
                return TextContentResp(idNode, string.IsNullOrWhiteSpace(text) ? $"No saved memory for '{app}'." : text);
            }

            if (tname.Equals("memory_save", StringComparison.OrdinalIgnoreCase))
            {
                var app = targs?["app"]?.GetValue<string?>() ?? "";
                var workflow = targs?["workflow"]?.GetValue<string?>() ?? "";
                var body = targs?["body"]?.GetValue<string?>() ?? "";
                var provStr = targs?["provenance"]?.GetValue<string?>() ?? "verified_pc";
                var version = targs?["appVersion"]?.GetValue<string?>() ?? "Win11";
                var prov = provStr.ToLowerInvariant() switch
                {
                    "researched" => MemoryProvenance.Researched,
                    "inferred" => MemoryProvenance.Inferred,
                    "stale" => MemoryProvenance.Stale,
                    _ => MemoryProvenance.VerifiedPc
                };
                try
                {
                    _memory.SaveSection(app, new AppMemorySection(workflow, prov, version, DateTime.UtcNow.ToString("yyyy-MM-dd"), null, body));
                    _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "memory_save", ["app"] = app, ["workflow"] = workflow });
                    return TextContentResp(idNode, $"Saved memory section '{workflow}' for '{app}'.");
                }
                catch (InvalidOperationException ex)
                {
                    return ErrorResp(idNode, -32602, ex.Message);
                }
            }

            if (tname.Equals("key_burst", StringComparison.OrdinalIgnoreCase))
            {
                var kbResp = await HandleKeyBurstAsync(idNode, targs, ct);
                AppendPendingLiveSteering(kbResp);
                return kbResp;
            }

            if (tname.Equals("repeat_until", StringComparison.OrdinalIgnoreCase))
            {
                var ruResp = await HandleRepeatUntilAsync(idNode, targs, ct);
                AppendPendingLiveSteering(ruResp);
                return ruResp;
            }

            if (tname.Equals("screen_write", StringComparison.OrdinalIgnoreCase))
            {
                return HandleScreenWrite(idNode, targs);
            }

            if (tname.Equals("screen_clear", StringComparison.OrdinalIgnoreCase))
            {
                return HandleScreenClear(idNode, targs);
            }

            if (tname.Equals("pilot_cursor", StringComparison.OrdinalIgnoreCase))
            {
                return HandlePilotCursor(idNode, targs, sensitiveScope);
            }

            if (tname.Equals("speak", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleSpeakAsync(idNode, targs, sensitiveScope, ct);
            }

            if (tname.Equals("launch", StringComparison.OrdinalIgnoreCase) &&
                targs is not null &&
                targs["args"] is JsonArray argsArr)
            {
                var joined = string.Join(" ", argsArr.Select(a => a?.GetValue<string?>()?.Trim() ?? "").Where(s => s.Length > 0));
                targs["args"] = joined;
            }

            if (RequestsImageOutput(targs))
            {
                lock (_stateLock) _imagesUsedThisTurn++;
            }

            if (tname.Equals("act", StringComparison.OrdinalIgnoreCase) &&
                CheckActOcclusion(targs, out var occlusionError))
            {
                _audit.Log("mcp_occlusion_blocked", new JsonObject { ["reason"] = occlusionError });
                RecordTurnTraceError("act", occlusionError);
                return ErrorResp(idNode, -32012, occlusionError);
            }

            var isAct = tname.Equals("act", StringComparison.OrdinalIgnoreCase) && targs is not null;
            if (!isAct)
                EmitOverlayForTool(tname, targs);

            var toolSw = Stopwatch.StartNew();
            _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = tname, ["args"] = targs?.DeepClone() });
            bool ranNativeBurst = false;
            JsonObject resp;
            if (isAct)
            {
                var effectivePace = sensitiveScope is not null ? "normal" : actPace;
                (resp, ranNativeBurst) = await ForwardActWithClickPacingAsync(@params, targs!, idNode, effectivePace, actPaceMs, ct);
            }
            else
            {
                resp = await _backend.ForwardRequestAsync("tools/call", @params, idNode, ct);
            }
            toolSw.Stop();
            try { ToolExecutionMeasured?.Invoke(tname, toolSw.ElapsedMilliseconds); } catch { }

            if (tname.Equals("windows", StringComparison.OrdinalIgnoreCase))
            {
                FilterSensitiveWindows(resp);
            }
            else if (tname.Equals("look", StringComparison.OrdinalIgnoreCase))
            {
                if (sensitiveScope is not null)
                {
                    if (!FilterAndRedactSensitiveResponse(resp, sensitiveScope, checkAnchor: true, out var pauseReason))
                    {
                        _sensitiveState!.Pause(pauseReason);
                        SensitiveSessionPaused?.Invoke(pauseReason);
                        return ErrorResp(idNode, -32011, $"Sensitive Session paused: {pauseReason}");
                    }
                }
                else
                {
                    CacheElementBounds(resp);
                    CheckAppVersionStaleness(resp);
                    RecordTurnTrace(tname, targs, resp, ranNativeBurst: false);
                    CompactToolResponse(tname, resp);
                    AnnotateVisionImages(resp, TryGetWindowHwnd(targs));
                }
            }
            else if (tname.Equals("act", StringComparison.OrdinalIgnoreCase))
            {
                if (sensitiveScope is not null)
                {
                    FilterAndRedactSensitiveResponse(resp, sensitiveScope, checkAnchor: false, out _);
                }
                else
                {
                    RecordTurnTrace(tname, targs, resp, ranNativeBurst);
                    if (!ranNativeBurst)
                    {
                        RecordCoordinateClicksFromActArgs(targs, TryGetWindowHwnd(targs));
                        InvalidateElementCache();
                    }
                    CompactToolResponse(tname, resp);
                    AnnotateVisionImages(resp, TryGetWindowHwnd(targs));
                }
            }
            else if (tname.Equals("launch", StringComparison.OrdinalIgnoreCase))
            {
                await HandleLaunchFocusAndOverlayAsync(targs, resp, ct);
                RecordTurnTrace(tname, targs, resp, ranNativeBurst: false);
            }

            if (TryGetWindowHwnd(targs) is long activeHwnd && activeHwnd > 0)
            {
                lock (_stateLock) _lastActiveHwnd = activeHwnd;
            }

            AppendPendingLiveSteering(resp);
            return resp;
        }

        return await _backend.ForwardRequestAsync(method, @params, idNode, ct);
    }

    private void AppendPendingLiveSteering(JsonObject resp)
    {
        var directives = DrainLiveSteering();
        if (directives.Count == 0) return;

        var combined = string.Join("\n", directives);
        var banner = $"\n\n[LIVE_USER_STEERING — APPLY IMMEDIATELY WITHOUT STOPPING CURRENT TASK]\n{combined}";

        if (resp["result"] is JsonObject result)
        {
            if (result["content"] is not JsonArray contentArr)
            {
                contentArr = new JsonArray();
                result["content"] = contentArr;
            }

            var firstText = contentArr.OfType<JsonObject>()
                .FirstOrDefault(c => string.Equals(c["type"]?.GetValue<string?>(), "text", StringComparison.OrdinalIgnoreCase));
            if (firstText is not null)
            {
                var existing = firstText["text"]?.GetValue<string?>() ?? "";
                firstText["text"] = existing + banner;
            }
            else
            {
                contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = banner.TrimStart() });
            }
        }

        _audit.Log("mcp_live_steering_delivered", new JsonObject { ["count"] = directives.Count });
        try { LiveSteeringDelivered?.Invoke(combined); } catch { }
    }

    private bool ValidateActStepsInScope(JsonObject targs, SensitiveScope scope, out string reason)
    {
        reason = "Target is outside the approved Sensitive Session region.";
        if (targs["steps"] is not JsonArray steps) return false;

        foreach (var item in steps)
        {
            if (item is not JsonObject step) return false;
            var kind = step["kind"]?.GetValue<string?>()?.ToLowerInvariant() ?? "";
            var target = step["target"]?.ToJsonString()?.Trim('"') ?? "";

            if (kind == "wait_change")
            {
                reason = "wait_change pixel sampling is disabled during Sensitive Session.";
                return false;
            }

            if (kind == "drag" &&
                TryExtractJsonPoint(step["from"], out int fx, out int fy) &&
                TryExtractJsonPoint(step["to"], out int dtx, out int dty))
            {
                if (!scope.Rect.ContainsPoint(fx, fy) || !scope.Rect.ContainsPoint(dtx, dty))
                {
                    reason = "Requested drag endpoints are outside approved scope bounds.";
                    return false;
                }
                continue;
            }

            if (step["x"]?.GetValue<int?>() is int px && step["y"]?.GetValue<int?>() is int py)
            {
                if (!scope.Rect.ContainsPoint(px, py))
                {
                    reason = $"Requested coordinate action ({kind}) outside approved scope bounds.";
                    return false;
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(target) && target.Contains(','))
            {
                var parts = target.Split(',');
                if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out int tx) && int.TryParse(parts[1].Trim(), out int ty))
                {
                    if (!scope.Rect.ContainsPoint(tx, ty))
                    {
                        reason = $"Requested coordinate action ({kind}) outside approved scope bounds.";
                        return false;
                    }
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(target))
            {
                bool found;
                (int X, int Y, int W, int H) rect;
                lock (_stateLock) found = _lastElementBounds.TryGetValue(target, out rect);
                if (!found || !scope.Rect.ContainsRect(new ScopeRect(rect.X, rect.Y, rect.W, rect.H), tolerancePx: 6))
                {
                    reason = $"Target '{target}' ({kind}) is outside or not verified inside the approved scope.";
                    return false;
                }
                continue;
            }

            if (step["selector"] is JsonObject sel)
            {
                var aid = sel["automationId"]?.GetValue<string?>();
                var sname = sel["name"]?.GetValue<string?>();
                bool found = false;
                (int X, int Y, int W, int H) rect = default;
                lock (_stateLock)
                {
                    if (!string.IsNullOrWhiteSpace(aid)) found = _lastElementBounds.TryGetValue(aid, out rect);
                    if (!found && !string.IsNullOrWhiteSpace(sname)) found = _lastElementBounds.TryGetValue(sname, out rect);
                }
                if (!found || !scope.Rect.ContainsRect(new ScopeRect(rect.X, rect.Y, rect.W, rect.H), tolerancePx: 6))
                {
                    reason = $"Selector ({kind}) is outside or not verified inside the approved scope.";
                    return false;
                }
                continue;
            }

            if (kind is "key" or "wait")
            {
                bool hasInScopeObs;
                lock (_stateLock) hasInScopeObs = _lastElementBounds.Count > 0;
                if (!hasInScopeObs)
                {
                    reason = $"No verified in-scope observation before {kind} action.";
                    return false;
                }
                continue;
            }

            reason = $"Action '{kind}' has no verified in-scope target.";
            return false;
        }
        return true;
    }

    private bool FilterAndRedactSensitiveResponse(JsonObject resp, SensitiveScope scope, bool checkAnchor, out string pauseReason)
    {
        pauseReason = "";
        if (resp["result"] is not JsonObject result) return true;

        var redactor = _sensitiveState!.Redactor;
        var opts = scope.RedactionOptions;
        var sc = result["structuredContent"] as JsonObject;
        var survivingLines = new List<string>();
        var allowedIndices = new HashSet<int>();
        var deniedIndices = new HashSet<int>();

        if (sc?["elements"] is JsonArray elems)
        {
            if (scope.RootElementIndex.HasValue)
                allowedIndices.Add(scope.RootElementIndex.Value);

            foreach (var el in elems)
            {
                if (el is not JsonObject obj) continue;
                int? idx = obj["index"]?.GetValue<int?>();
                int? parentIdx = obj["parent"]?.GetValue<int?>();
                var role = obj["role"]?.GetValue<string?>();
                var name = obj["name"]?.GetValue<string?>();

                if (idx.HasValue && parentIdx.HasValue && deniedIndices.Contains(parentIdx.Value))
                {
                    deniedIndices.Add(idx.Value);
                    continue;
                }

                if (opts.RedactSidebar && RedactionEngine.IsDeniedRoleOrName(role, name) &&
                    (!scope.RootElementIndex.HasValue || idx != scope.RootElementIndex.Value))
                {
                    if (idx.HasValue) deniedIndices.Add(idx.Value);
                    continue;
                }

                if (idx.HasValue && parentIdx.HasValue && allowedIndices.Contains(parentIdx.Value))
                    allowedIndices.Add(idx.Value);
            }

            lock (_stateLock)
            {
                _lastElementBounds.Clear();
                string? firstAnchorCandidate = null;
                bool anchorMatched = string.IsNullOrWhiteSpace(scope.AnchorSignature);

                foreach (var el in elems)
                {
                    if (el is not JsonObject obj) continue;
                    int? idx = obj["index"]?.GetValue<int?>();
                    if (idx.HasValue && deniedIndices.Contains(idx.Value)) continue;

                    if (!TryParseBounds(obj["bounds"], out var rect)) continue;
                    var sRect = new ScopeRect(rect.X, rect.Y, rect.W, rect.H);
                    if (!scope.Rect.ContainsRect(sRect, tolerancePx: 6)) continue;

                    if (scope.RootElementIndex.HasValue && idx.HasValue &&
                        allowedIndices.Count > 1 && !allowedIndices.Contains(idx.Value))
                    {
                        continue;
                    }

                    var role = obj["role"]?.GetValue<string?>() ?? "element";
                    var name = obj["name"]?.GetValue<string?>() ?? "";
                    var val = obj["value"]?.GetValue<string?>() ?? "";
                    var autoId = obj["automationId"]?.GetValue<string?>();

                    if (checkAnchor && !anchorMatched && !string.IsNullOrWhiteSpace(name))
                    {
                        firstAnchorCandidate ??= name;
                        if (string.Equals(RedactionEngine.ComputeAnchorHash(name), scope.AnchorSignature, StringComparison.Ordinal))
                            anchorMatched = true;
                    }

                    if (idx.HasValue)
                    {
                        _lastElementBounds[$"[{idx.Value}]"] = rect;
                        _lastElementBounds[idx.Value.ToString()] = rect;
                    }
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var redactedName = redactor.Redact(name, opts);
                        _lastElementBounds.TryAdd(name, rect);
                        _lastElementBounds.TryAdd(redactedName, rect);
                        name = redactedName;
                    }
                    if (!string.IsNullOrWhiteSpace(autoId))
                        _lastElementBounds.TryAdd(autoId, rect);
                    if (!string.IsNullOrWhiteSpace(val))
                        val = redactor.Redact(val, opts);

                    var idxTag = idx.HasValue ? $"[{idx.Value}] " : "";
                    var valTag = string.IsNullOrEmpty(val) ? "" : $" value=\"{val}\"";
                    survivingLines.Add($"{idxTag}{role} \"{name}\"{valTag} [{rect.X},{rect.Y},{rect.W},{rect.H}]");
                }

                if (checkAnchor && !anchorMatched && !string.IsNullOrWhiteSpace(firstAnchorCandidate))
                {
                    pauseReason = "Conversation/anchor changed inside scoped window. Re-confirm to continue.";
                    return false;
                }
            }
        }

        var filteredContent = new JsonArray();
        var obsId = sc?["observation"]?.GetValue<string?>();
        if (survivingLines.Count > 0)
        {
            var header = $"Scoped window (hwnd={scope.Hwnd}){(obsId is not null ? $" observation={obsId}" : "")}\n";
            filteredContent.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = header + string.Join("\n", survivingLines)
            });
        }
        else if (result["content"] is JsonArray origContent)
        {
            foreach (var item in origContent)
            {
                if (item is not JsonObject cObj) continue;
                var ctype = cObj["type"]?.GetValue<string?>() ?? "";
                if (string.Equals(ctype, "text", StringComparison.OrdinalIgnoreCase))
                {
                    // If structuredContent.elements existed and 0 elements survived, do NOT leak raw unfiltered text!
                    if (sc?["elements"] is JsonArray)
                    {
                        filteredContent.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"Scoped window (hwnd={scope.Hwnd}){(obsId is not null ? $" observation={obsId}" : "")}: 0 in-scope elements."
                        });
                    }
                    else
                    {
                        var txt = cObj["text"]?.GetValue<string?>() ?? "";
                        filteredContent.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = redactor.Redact(txt, opts)
                        });
                    }
                }
                else if (string.Equals(ctype, "image", StringComparison.OrdinalIgnoreCase) && scope.AllowImages)
                {
                    var b64 = cObj["data"]?.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(b64) && SensitiveImageCropper is not null)
                    {
                        try
                        {
                            var rawBytes = Convert.FromBase64String(b64);
                            var winRect = scope.InitialWindowRect;
                            var cropped = SensitiveImageCropper(rawBytes, winRect, scope.Rect);
                            if (cropped is { Length: > 0 })
                            {
                                filteredContent.Add(new JsonObject
                                {
                                    ["type"] = "image",
                                    ["mimeType"] = "image/png",
                                    ["data"] = Convert.ToBase64String(cropped)
                                });
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        // Preserve cropped images even when survivingLines > 0
        if (survivingLines.Count > 0 && scope.AllowImages && result["content"] is JsonArray imgSource && SensitiveImageCropper is not null)
        {
            foreach (var item in imgSource)
            {
                if (item is not JsonObject cObj) continue;
                if (!string.Equals(cObj["type"]?.GetValue<string?>(), "image", StringComparison.OrdinalIgnoreCase)) continue;
                var b64 = cObj["data"]?.GetValue<string?>();
                if (string.IsNullOrWhiteSpace(b64)) continue;
                try
                {
                    var cropped = SensitiveImageCropper(Convert.FromBase64String(b64), scope.InitialWindowRect, scope.Rect);
                    if (cropped is { Length: > 0 })
                    {
                        filteredContent.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["mimeType"] = "image/png",
                            ["data"] = Convert.ToBase64String(cropped)
                        });
                    }
                }
                catch { }
            }
        }

        result.Remove("structuredContent");
        result["content"] = filteredContent;
        return true;
    }

    private void AnnotateVisionImages(JsonObject resp, long? targetHwnd = null)
    {
        if (VisionImageAnnotatorWithContext is null && VisionImageAnnotator is null) return;
        if (resp["result"]?["content"] is not JsonArray contentArr || contentArr.Count == 0) return;

        int originX = 0, originY = 0;
        if (targetHwnd is long th && th > 0)
            (originX, originY) = ResolveWindowOrigin(th);

        List<(int X, int Y)>? clickedPoints = null;
        lock (_stateLock)
        {
            if (_lastClickedPoints.Count > 0)
            {
                clickedPoints = _lastClickedPoints.ToList();
                _lastClickedPoints.Clear();
            }
        }

        int annotatedW = 0;
        int annotatedH = 0;
        bool annotatedAny = false;

        foreach (var item in contentArr)
        {
            if (item is not JsonObject cObj) continue;
            if (!string.Equals(cObj["type"]?.GetValue<string?>(), "image", StringComparison.OrdinalIgnoreCase)) continue;
            var b64 = cObj["data"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(b64)) continue;

            var mime = cObj["mimeType"]?.GetValue<string?>() ?? "image/png";
            try
            {
                var raw = Convert.FromBase64String(b64);
                var stamped = VisionImageAnnotatorWithContext is not null
                    ? VisionImageAnnotatorWithContext(raw, mime, originX, originY, clickedPoints)
                    : VisionImageAnnotator!(raw, mime);
                if (stamped is { Bytes.Length: > 0 } res)
                {
                    cObj["data"] = Convert.ToBase64String(res.Bytes);
                    cObj["mimeType"] = res.MimeType;
                    annotatedW = res.Width;
                    annotatedH = res.Height;
                    annotatedAny = true;
                }
            }
            catch (Exception ex)
            {
                DiagnosticErrorLogger.Shared.Log("McpBridgeServer.AnnotateVisionImages", ex);
            }
        }

        if (!annotatedAny || annotatedW <= 0 || annotatedH <= 0) return;

        var clickHint = clickedPoints is { Count: > 0 }
            ? $" Magenta CLICK(x,y) crosshair marks your last click(s) ({string.Join(", ", clickedPoints.Select(p => $"{p.X},{p.Y}"))}) — if it missed, shift directly to the target."
            : "";
        var note = $"\n[VISION_GRID: {annotatedW}x{annotatedH} px (unified screen origin {originX},{originY}; solid CYAN lines every 200px with CENTERED x,y pills; dashed AMBER lines at odd 100px). Every label is an exact screen pixel coordinate.{clickHint}]";
        var firstText = contentArr.OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(c["type"]?.GetValue<string?>(), "text", StringComparison.OrdinalIgnoreCase));
        if (firstText is not null)
        {
            var cur = firstText["text"]?.GetValue<string?>() ?? "";
            if (!cur.Contains("[VISION_GRID:", StringComparison.Ordinal))
                firstText["text"] = cur + note;
        }
        else
        {
            contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = note.TrimStart() });
        }
    }

    private static readonly Regex ProminentButtonRegex = new(
        @"\b(play|start|choose|continue|submit|new game|restart|rematch|confirm|next|ok|save|resign)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string BuildExactRectsSummary(JsonObject? structuredContent)
    {
        if (structuredContent is null || structuredContent["elements"] is not JsonArray elems || elems.Count == 0)
            return string.Empty;

        int winW = 1920, winH = 1080;
        if (TryParseBounds(structuredContent["frame"], out var frameRect) && frameRect.W > 0 && frameRect.H > 0)
        {
            winW = frameRect.W;
            winH = frameRect.H;
        }

        var largeContainers = new List<(int Area, string Line)>();
        var keyButtons = new List<string>();

        foreach (var item in elems)
        {
            if (item is not JsonObject obj) continue;
            if (!TryParseBounds(obj["bounds"] ?? obj["rect"] ?? obj["bbox"], out var r)) continue;
            if (r.W <= 0 || r.H <= 0) continue;

            int idx = obj["index"]?.GetValue<int?>() ?? -1;
            var role = (obj["role"]?.GetValue<string?>() ?? "").Trim();
            var name = (obj["name"]?.GetValue<string?>() ?? "").Trim();
            int cx = r.X + r.W / 2;
            int cy = r.Y + r.H / 2;

            bool isFullWindowCover = r.W >= winW * 0.92 && r.H >= winH * 0.90;
            if (idx > 1 && !isFullWindowCover && r.W >= 250 && r.H >= 250 &&
                (role.Equals("group", StringComparison.OrdinalIgnoreCase) ||
                 role.Equals("canvas", StringComparison.OrdinalIgnoreCase) ||
                 role.Equals("image", StringComparison.OrdinalIgnoreCase) ||
                 role.Equals("custom", StringComparison.OrdinalIgnoreCase) ||
                 role.Equals("pane", StringComparison.OrdinalIgnoreCase) ||
                 role.Equals("region", StringComparison.OrdinalIgnoreCase)))
            {
                var label = string.IsNullOrWhiteSpace(name) ? "" : $" \"{name[..Math.Min(28, name.Length)]}\"";
                largeContainers.Add((r.W * r.H, $"[{idx}] {role}{label} rect=[{r.X},{r.Y},{r.W},{r.H}] center={cx},{cy}"));
            }

            if (keyButtons.Count < 6 &&
                (role.Equals("button", StringComparison.OrdinalIgnoreCase) || role.Equals("link", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(name) &&
                name.Length <= 32 &&
                ProminentButtonRegex.IsMatch(name))
            {
                keyButtons.Add($"[{idx}] {role} \"{name}\" rect=[{r.X},{r.Y},{r.W},{r.H}] center={cx},{cy}");
            }
        }

        var lines = new List<string>();
        foreach (var c in largeContainers.OrderByDescending(x => x.Area).Take(4))
            lines.Add(c.Line);
        lines.AddRange(keyButtons);

        if (lines.Count == 0) return string.Empty;
        return "\n[EXACT_RECTS]\n" + string.Join("\n", lines);
    }

    private static void CompactToolResponse(string toolName, JsonObject resp)
    {
        if (resp["result"] is not JsonObject result) return;
        if (result["content"] is not JsonArray contentArr || contentArr.Count == 0) return;

        // Extract exact screen-pixel [x,y,w,h] rects for large boards/canvases and key buttons BEFORE stripping structuredContent
        string exactRects = (toolName.Equals("look", StringComparison.OrdinalIgnoreCase) ||
                             toolName.Equals("act", StringComparison.OrdinalIgnoreCase))
            ? BuildExactRectsSummary(result["structuredContent"] as JsonObject)
            : string.Empty;

        // Remove duplicate structuredContent on look/act when content[] already carries the text/image payload
        // so agy cli never spills oversized JSON responses to .system_generated/steps/.../output.txt.
        result.Remove("structuredContent");

        if (!toolName.Equals("act", StringComparison.OrdinalIgnoreCase) &&
            !toolName.Equals("look", StringComparison.OrdinalIgnoreCase)) return;

        bool appendedRects = false;
        foreach (var item in contentArr)
        {
            if (item is not JsonObject cObj) continue;
            if (!string.Equals(cObj["type"]?.GetValue<string?>(), "text", StringComparison.OrdinalIgnoreCase)) continue;
            var text = cObj["text"]?.GetValue<string?>();
            if (text is null) continue;

            if (ContainsHandOffText(text))
            {
                text += "\n[BRIDGE_NOTE: Retry this call immediately with foreground=true — DesktopPilot's native Approval Banner (or Auto-Allow) handles user consent. Do NOT ask the user 'Say yes' in chat.]";
                cObj["text"] = text;
            }

            if (toolName.Equals("act", StringComparison.OrdinalIgnoreCase) && text.Length > 6000)
            {
                text = text[..2600] + "\n... [compacted by DesktopPilot bridge] ...\n" + text[^2600..];
                cObj["text"] = text;
            }

            if (!appendedRects && !string.IsNullOrEmpty(exactRects) && !text.Contains("[EXACT_RECTS]", StringComparison.Ordinal))
            {
                cObj["text"] = text + exactRects;
                appendedRects = true;
            }
        }
    }

    private async Task HandleLaunchFocusAndOverlayAsync(JsonObject? targs, JsonObject resp, CancellationToken ct)
    {
        var sc = resp["result"]?["structuredContent"] as JsonObject;
        var app = targs?["app"]?.GetValue<string?>() ?? "app";
        var filterHint = Path.GetFileNameWithoutExtension(app.Trim());

        long hwnd = sc is not null
            ? (TryGetLong(sc["nativeWindow"]) ??
               TryGetLong(sc["bound"]) ??
               TryGetLong((sc["window"] as JsonObject)?["hwnd"]) ??
               TryGetLong(((sc["windows"] as JsonArray)?.FirstOrDefault() as JsonObject)?["hwnd"]) ??
               0)
            : 0;

        // If launching into an already-running browser (e.g. Brave new tab), Nexus may omit hwnd.
        // Resolve the real hwnd locally (< 100ms) when desktop focus/overlay hooks are active
        // so the LLM never wastes an extra windows() round-trip!
        bool hasDesktopHooks = BringLaunchedAppsToFront || LaunchedWindowActivated is not null || WindowRectResolver is not null;
        if (hwnd <= 0 && hasDesktopHooks && !string.IsNullOrWhiteSpace(filterHint) && !filterHint.Contains(':'))
        {
            try
            {
                var winResp = await _backend.ForwardRequestAsync("tools/call", new JsonObject
                {
                    ["name"] = "windows",
                    ["arguments"] = new JsonObject { ["filter"] = filterHint }
                }, new JsonObject { ["internal_launch_resolve"] = true }, ct);

                var wins = winResp["result"]?["structuredContent"]?["windows"] as JsonArray;
                if (wins is not null)
                {
                    foreach (var w in wins)
                    {
                        if (w is not JsonObject wObj) continue;
                        var title = wObj["title"]?.GetValue<string?>();
                        var proc = wObj["process"]?.GetValue<string?>();
                        if (SafetyPolicy.IsSensitiveWindow(title, proc)) continue;
                        if (TryGetLong(wObj["hwnd"]) is long foundHwnd && foundHwnd > 0)
                        {
                            hwnd = foundHwnd;
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        if (hwnd <= 0) return;

        bool isSensitive;
        lock (_stateLock) isSensitive = _sensitiveWindowIds.Contains(hwnd.ToString());
        if (isSensitive) return;

        if (BringLaunchedAppsToFront)
        {
            try
            {
                // Local Win32 SetForegroundWindow (< 5ms) avoids an extra Nexus window(front) RPC round-trip
                if (LaunchedWindowActivated is not null)
                    LaunchedWindowActivated(hwnd);
                else
                    await _backend.ForwardRequestAsync("tools/call", new JsonObject
                    {
                        ["name"] = "window",
                        ["arguments"] = new JsonObject
                        {
                            ["action"] = "front",
                            ["hwnd"] = hwnd
                        }
                    }, new JsonObject { ["internal"] = true }, ct);
            }
            catch { }
        }

        // Append resolved hwnd into the text response so the LLM can call look(window=hwnd) directly
        if (resp["result"]?["content"] is JsonArray contentArr)
        {
            var firstText = contentArr.OfType<JsonObject>()
                .FirstOrDefault(c => string.Equals(c["type"]?.GetValue<string?>(), "text", StringComparison.OrdinalIgnoreCase));
            var existing = firstText?["text"]?.GetValue<string?>() ?? "";
            if (!existing.Contains(hwnd.ToString(), StringComparison.Ordinal))
            {
                var tag = $"\n[RESOLVED_WINDOW hwnd={hwnd} app={filterHint}]";
                if (firstText is not null) firstText["text"] = existing + tag;
                else contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = tag.TrimStart() });
            }
        }

        if (WindowRectResolver?.Invoke(hwnd) is { W: > 0, H: > 0 } rect)
        {
            SafeRaiseOverlayIntent(new OverlayIntent(
                $"Opened {app}",
                rect.X,
                rect.Y,
                rect.W,
                rect.H,
                ControlType: null,
                StepNumber: NextTurnStep(),
                Verb: "open",
                Mood: CursorMood.Acting));
        }
    }

    private void CheckAppVersionStaleness(JsonObject resp)
    {
        var sc = resp["result"]?["structuredContent"] as JsonObject;
        if (sc is null) return;

        var rawApp = sc["app"]?.GetValue<string?>() ?? sc["process"]?.GetValue<string?>();
        int pid = sc["processId"]?.GetValue<int?>() ?? 0;
        if (string.IsNullOrWhiteSpace(rawApp) || pid <= 0) return;

        var appName = Path.GetFileNameWithoutExtension(rawApp.Trim());
        if (string.IsNullOrWhiteSpace(appName)) return;

        lock (_stateLock)
        {
            if (_checkedAppVersions.ContainsKey(appName)) return;
        }

        var detected = _versionDetector.TryGetVersionByPid(pid);
        if (string.IsNullOrWhiteSpace(detected)) return;

        lock (_stateLock)
        {
            _checkedAppVersions[appName] = detected;
        }

        int stale = _memory.MarkStaleIfVersionChanged(appName, detected);
        if (stale <= 0) return;

        _audit.Log("memory_marked_stale", new JsonObject
        {
            ["app"] = appName,
            ["version"] = detected,
            ["staleCount"] = stale
        });

        var notice = $"\n[Memory notice: {appName} updated to v{detected}; {stale} workflow(s) marked stale — re-verify and update via memory_save.]";
        if (resp["result"]?["content"] is JsonArray contentArr)
        {
            contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = notice });
        }
    }

    private bool IsTargetingSensitiveWindow(JsonObject? targs)
    {
        if (targs is null) return false;
        string? w = targs["window"]?.ToJsonString().Trim('"');
        string? h = targs["hwnd"]?.ToJsonString().Trim('"');
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(w) && _sensitiveWindowIds.Contains(w)) return true;
            if (!string.IsNullOrWhiteSpace(h) && _sensitiveWindowIds.Contains(h)) return true;
        }
        return SafetyPolicy.IsSensitiveWindow(w, w);
    }

    private static bool RequestsImageOutput(JsonObject? args)
    {
        if (args is null) return false;
        if (args["image"] is JsonValue img && img.TryGetValue<bool>(out var iv) && iv) return true;
        if (args["capture_screenshot"] is JsonValue cs && cs.TryGetValue<bool>(out var cv) && cv) return true;
        var show = args["show"]?.GetValue<string?>();
        var then = args["then"]?.GetValue<string?>();
        return string.Equals(show, "image", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(show, "both", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(then, "image", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(then, "both", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsHandOffText(string text) =>
        text.Contains("handOff", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("without the mouse", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("bringing the browser in front", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("leave me the PC", StringComparison.OrdinalIgnoreCase);

    internal static List<JsonArray> SplitStepsForConsecutiveClickPacing(JsonArray steps)
    {
        var chunks = new List<JsonArray>();
        if (steps.Count == 0) return chunks;

        var current = new JsonArray();
        string? prevKind = null;
        foreach (var item in steps)
        {
            var curKind = (item as JsonObject)?["kind"]?.GetValue<string?>()?.ToLowerInvariant();
            if (current.Count > 0 && prevKind == "click" && curKind == "click")
            {
                chunks.Add(current);
                current = new JsonArray();
            }
            current.Add(item?.DeepClone());
            prevKind = curKind;
        }
        if (current.Count > 0)
            chunks.Add(current);

        return chunks;
    }

    private static bool ShouldAbortPacedAct(JsonObject resp)
    {
        if (resp["error"] is not null) return true;
        if (resp["result"] is not JsonObject result) return false;
        if (result["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var isErr) && isErr) return true;

        if (result["structuredContent"] is JsonObject sc)
        {
            if (sc["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && !ok) return true;
            if (sc["handOff"] is not null) return true;
        }

        if (result["content"] is JsonArray contentArr)
        {
            foreach (var item in contentArr)
            {
                var txt = (item as JsonObject)?["text"]?.GetValue<string?>();
                if (!string.IsNullOrEmpty(txt) && ContainsHandOffText(txt))
                    return true;
            }
        }

        return false;
    }

    private static bool IsLocalDelayWaitStep(JsonObject step, out int delayMs)
    {
        delayMs = 0;
        if (!string.Equals(step["kind"]?.GetValue<string?>(), "wait", StringComparison.OrdinalIgnoreCase))
            return false;
        if (step["expect"] is not null)
            return false;
        int? raw = TryGetNumericInt(step["ms"]) ?? TryGetNumericInt(step["duration_ms"]);
        if (!raw.HasValue) return false;
        delayMs = Math.Clamp(raw.Value, 10, 5000);
        return true;
    }

    private static bool ContainsWaitChangeStep(JsonObject targs) =>
        targs["steps"] is JsonArray arr &&
        arr.OfType<JsonObject>().Any(s => string.Equals(s["kind"]?.GetValue<string?>(), "wait_change", StringComparison.OrdinalIgnoreCase));

    private async Task<(JsonObject Response, bool RanNativeBurst)> ForwardActWithClickPacingAsync(
        JsonNode? @params,
        JsonObject targs,
        JsonNode idNode,
        string pace,
        int paceMs,
        CancellationToken ct)
    {
        bool hasWaitChange = ContainsWaitChangeStep(targs);
        bool wantsBurst = string.Equals(pace, "burst", StringComparison.OrdinalIgnoreCase) || hasWaitChange;
        if (wantsBurst &&
            _mouseBurstInjector is not null &&
            _sensitiveState?.IsActive != true &&
            targs["foreground"] is JsonValue fgv && fgv.TryGetValue<bool>(out var isFg) && isFg &&
            TryGetWindowHwnd(targs) is long burstHwnd && burstHwnd > 0 &&
            TryBuildMouseBurstSteps(targs, burstHwnd, out var burstSteps))
        {
            var burstResp = await ExecuteMouseBurstAsync(burstHwnd, targs, burstSteps, paceMs, idNode, ct);
            return (burstResp, true);
        }

        if (hasWaitChange)
        {
            return (ErrorResp(idNode, -32602,
                "wait_change requires foreground=true, a valid target window hwnd, coordinate steps, and is disabled during Sensitive Session."), false);
        }

        if (targs["steps"] is not JsonArray actSteps || actSteps.Count == 0)
        {
            EmitOverlayForTool("act", targs);
            return (await _backend.ForwardRequestAsync("tools/call", @params, idNode, ct), false);
        }

        // Split around pure local wait(ms) steps AND consecutive plain click steps
        var segments = new List<(JsonArray? Steps, int DelayMs)>();
        var pendingSteps = new JsonArray();
        foreach (var item in actSteps)
        {
            if (item is JsonObject st && IsLocalDelayWaitStep(st, out int waitMs))
            {
                if (pendingSteps.Count > 0)
                {
                    foreach (var chunk in SplitStepsForConsecutiveClickPacing(pendingSteps))
                        segments.Add((chunk, 0));
                    pendingSteps = new JsonArray();
                }
                segments.Add((null, waitMs));
            }
            else
            {
                pendingSteps.Add(item?.DeepClone());
            }
        }
        if (pendingSteps.Count > 0)
        {
            foreach (var chunk in SplitStepsForConsecutiveClickPacing(pendingSteps))
                segments.Add((chunk, 0));
        }

        if (segments.Count == 1 && segments[0].Steps is not null && segments[0].Steps!.Count == actSteps.Count)
        {
            EmitOverlayForTool("act", targs);
            return (await _backend.ForwardRequestAsync("tools/call", @params, idNode, ct), false);
        }

        int lastStepSegmentIndex = segments.FindLastIndex(s => s.Steps is not null);
        if (lastStepSegmentIndex < 0)
        {
            foreach (var seg in segments)
            {
                if (IsStopped)
                    return (ErrorResp(idNode, -32000, "Emergency Stop is active. Reset stop state before continuing."), false);
                if (seg.DelayMs > 0)
                    await Task.Delay(seg.DelayMs, ct);
            }
            return (TextContentResp(idNode, "wait completed"), false);
        }

        string? latestObservation = null;
        JsonObject? lastResp = null;

        for (int i = 0; i < segments.Count; i++)
        {
            if (IsStopped)
                return (ErrorResp(idNode, -32000, "Emergency Stop is active. Reset stop state before continuing."), false);

            var seg = segments[i];
            if (seg.Steps is null)
            {
                if (seg.DelayMs > 0)
                    await Task.Delay(seg.DelayMs, ct);
                continue;
            }

            bool isFinal = i == lastStepSegmentIndex;
            var chunkArgs = (JsonObject)targs.DeepClone();
            chunkArgs["steps"] = seg.Steps;
            if (!string.IsNullOrWhiteSpace(latestObservation) && chunkArgs.ContainsKey("observation"))
                chunkArgs["observation"] = latestObservation;

            if (!isFinal)
            {
                chunkArgs["then"] = "none";
                chunkArgs["settle_ms"] = 0;
            }

            EmitOverlayForTool("act", chunkArgs);

            var chunkParams = new JsonObject
            {
                ["name"] = "act",
                ["arguments"] = chunkArgs
            };
            lastResp = await _backend.ForwardRequestAsync("tools/call", chunkParams, idNode, ct);

            if (!isFinal)
            {
                if (ShouldAbortPacedAct(lastResp))
                    return (lastResp, false);

                var nextObs = lastResp["result"]?["structuredContent"]?["observation"]?.GetValue<string?>();
                if (!string.IsNullOrWhiteSpace(nextObs))
                    latestObservation = nextObs;

                // Only insert ConsecutiveClickDelayMs when the next segment is another click chunk (not an explicit wait segment)
                bool nextIsExplicitWait = i + 1 < segments.Count && segments[i + 1].Steps is null;
                if (!nextIsExplicitWait && ConsecutiveClickDelayMs > 0)
                    await Task.Delay(ConsecutiveClickDelayMs, ct);
            }
        }

        return (lastResp!, false);
    }

    private (int X, int Y, int W, int H)? ResolveWindowFrame(long hwnd)
    {
        lock (_stateLock)
        {
            if (_lastElementBounds.TryGetValue($"hwnd:{hwnd}", out var wframe) && wframe.W > 0 && wframe.H > 0)
                return wframe;
        }
        if (WindowRectResolver?.Invoke(hwnd) is { W: > 0, H: > 0 } wrect)
            return wrect;
        return null;
    }

    private (int OriginX, int OriginY) ResolveWindowOrigin(long hwnd)
    {
        if (ResolveWindowFrame(hwnd) is { } frame)
            return (Math.Max(0, frame.X), Math.Max(0, frame.Y));
        return (0, 0);
    }

    /// <summary>
    /// Resolves a coordinate to true screen space without double-adding the window origin on non-maximized windows:
    /// - If (rawX, rawY) already lies inside the window's screen rectangle, it is already screen-absolute.
    /// - Only if (rawX, rawY) lies outside the window rect AND adding (originX, originY) places it inside, treat it as window-relative.
    /// </summary>
    public static (int ScreenX, int ScreenY) ResolvePointToScreen(int rawX, int rawY, (int X, int Y, int W, int H)? winRect)
    {
        if (winRect is not { W: > 0, H: > 0 } r)
            return (rawX, rawY);

        int ox = Math.Max(0, r.X);
        int oy = Math.Max(0, r.Y);
        if (ox == 0 && oy == 0)
            return (rawX, rawY);

        bool alreadyInside = rawX >= r.X && rawX <= r.X + r.W && rawY >= r.Y && rawY <= r.Y + r.H;
        if (alreadyInside)
            return (rawX, rawY);

        int shiftedX = ox + rawX;
        int shiftedY = oy + rawY;
        bool shiftedInside = shiftedX >= r.X && shiftedX <= r.X + r.W && shiftedY >= r.Y && shiftedY <= r.Y + r.H;
        return shiftedInside ? (shiftedX, shiftedY) : (rawX, rawY);
    }

    private void RecordClickedScreenPoints(IEnumerable<(int X, int Y)> points)
    {
        lock (_stateLock)
        {
            _lastClickedPoints.Clear();
            foreach (var p in points.Take(4))
                _lastClickedPoints.Add(p);
        }
    }

    private void RecordCoordinateClicksFromActArgs(JsonObject? targs, long? hwnd)
    {
        if (targs?["steps"] is not JsonArray steps || steps.Count == 0) return;
        var winRect = hwnd is long h && h > 0 ? ResolveWindowFrame(h) : null;
        var pts = new List<(int X, int Y)>();
        foreach (var item in steps)
        {
            if (item is not JsonObject st) continue;
            var kind = st["kind"]?.GetValue<string?>()?.Trim().ToLowerInvariant() ?? "";
            if (kind is "click" or "double_click" or "right_click" && TryExtractStepPoint(st, out int tx, out int ty))
                pts.Add(ResolvePointToScreen(tx, ty, winRect));
        }
        if (pts.Count > 0)
            RecordClickedScreenPoints(pts);
    }

    private bool TryBuildMouseBurstSteps(JsonObject targs, long hwnd, out List<MouseBurstStep> result)
    {
        result = [];
        if (targs["steps"] is not JsonArray steps || steps.Count == 0)
            return false;

        var winRect = ResolveWindowFrame(hwnd);

        foreach (var item in steps)
        {
            if (item is not JsonObject step) return false;
            var kindStr = step["kind"]?.GetValue<string?>()?.Trim().ToLowerInvariant() ?? "";

            if (kindStr is "click" or "double_click" or "right_click")
            {
                if (!TryExtractStepPoint(step, out int tx, out int ty))
                    return false;

                var kind = kindStr switch
                {
                    "double_click" => MouseBurstKind.DoubleClick,
                    "right_click" => MouseBurstKind.RightClick,
                    _ => MouseBurstKind.Click
                };
                var (sx, sy) = ResolvePointToScreen(tx, ty, winRect);
                result.Add(new MouseBurstStep(kind, sx, sy));
            }
            else if (kindStr == "drag")
            {
                if (!TryExtractJsonPoint(step["from"], out int fx, out int fy) ||
                    !TryExtractJsonPoint(step["to"], out int tx, out int ty))
                    return false;

                var (sfx, sfy) = ResolvePointToScreen(fx, fy, winRect);
                var (stx, sty) = ResolvePointToScreen(tx, ty, winRect);
                result.Add(new MouseBurstStep(MouseBurstKind.Drag, sfx, sfy, stx, sty));
            }
            else if (kindStr == "scroll")
            {
                if (!TryExtractStepPoint(step, out int sx, out int sy))
                    return false;

                int scrollX = TryGetNumericInt(step["scrollX"]) ?? 0;
                int scrollY = TryGetNumericInt(step["scrollY"]) ?? 0;
                if (scrollX == 0 && scrollY == 0)
                    scrollY = 5;

                var (rsx, rsy) = ResolvePointToScreen(sx, sy, winRect);
                result.Add(new MouseBurstStep(MouseBurstKind.Scroll, rsx, rsy, ScrollX: scrollX, ScrollY: scrollY));
            }
            else if (kindStr == "wait")
            {
                if (step["expect"] is not null)
                    return false;
                int ms = Math.Clamp(
                    TryGetNumericInt(step["ms"]) ?? TryGetNumericInt(step["duration_ms"]) ?? TryGetNumericInt(step["timeoutMs"]) ?? 200,
                    10,
                    5000);
                result.Add(new MouseBurstStep(MouseBurstKind.Wait, 0, 0, DurationMs: ms));
            }
            else if (kindStr == "wait_change")
            {
                if (!TryExtractStepPoint(step, out int wx, out int wy))
                    return false;
                int timeoutMs = Math.Clamp(
                    TryGetNumericInt(step["timeout_ms"]) ?? TryGetNumericInt(step["timeoutMs"]) ?? 10000,
                    200,
                    15000);
                int diff = Math.Clamp(
                    TryGetNumericInt(step["color_diff"]) ?? TryGetNumericInt(step["colorDiff"]) ?? 28,
                    5,
                    200);
                var expectColor = step["expect_color"]?.GetValue<string?>() ?? step["expectColor"]?.GetValue<string?>();
                var (swx, swy) = ResolvePointToScreen(wx, wy, winRect);
                result.Add(new MouseBurstStep(
                    MouseBurstKind.WaitChange,
                    swx,
                    swy,
                    TimeoutMs: timeoutMs,
                    ColorDiffThreshold: diff,
                    ExpectColor: expectColor));
            }
            else
            {
                return false;
            }
        }

        return result.Count > 0;
    }

    private static bool TryExtractStepPoint(JsonObject step, out int x, out int y)
    {
        x = 0;
        y = 0;

        if (TryExtractJsonPoint(step["point"], out x, out y))
            return true;

        if (TryGetNumericInt(step["x"]) is int px && TryGetNumericInt(step["y"]) is int py)
        {
            x = px;
            y = py;
            return true;
        }

        var target = step["target"]?.ToJsonString()?.Trim('"') ?? "";
        return TryParseCoordinateString(target, out x, out y);
    }

    private static bool TryExtractJsonPoint(JsonNode? node, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (node is JsonObject obj &&
            TryGetNumericInt(obj["x"]) is int ox &&
            TryGetNumericInt(obj["y"]) is int oy)
        {
            x = ox;
            y = oy;
            return true;
        }
        if (node is JsonValue val && val.TryGetValue<string>(out var str))
            return TryParseCoordinateString(str, out x, out y);
        return false;
    }

    private static bool TryParseCoordinateString(string? raw, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains(',')) return false;
        var parts = raw.Split(',');
        if (parts.Length != 2) return false;
        if (double.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dx) &&
            double.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dy))
        {
            x = (int)Math.Round(dx);
            y = (int)Math.Round(dy);
            return true;
        }
        return false;
    }

    private static int? TryGetNumericInt(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (val.TryGetValue<string>(out var s) &&
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return (int)Math.Round(parsed);
        return null;
    }

    private async Task<JsonObject> ExecuteMouseBurstAsync(
        long hwnd,
        JsonObject targs,
        IReadOnlyList<MouseBurstStep> steps,
        int paceMs,
        JsonNode idNode,
        CancellationToken ct)
    {
        var first = steps[0];
        SafeRaiseOverlayIntent(new OverlayIntent(
            $"burst ×{steps.Count}",
            Math.Max(0, first.ScreenX - 24),
            Math.Max(0, first.ScreenY - 24),
            48,
            48,
            ControlType: null,
            StepNumber: NextTurnStep(),
            Verb: "burst",
            Mood: CursorMood.Acting));

        _audit.Log("mcp_mouse_burst", new JsonObject
        {
            ["hwnd"] = hwnd,
            ["steps"] = steps.Count,
            ["pace_ms"] = paceMs
        });

        byte[]? beforeThumb = FrameThumbnailCapturer?.Invoke(hwnd);

        var res = await _mouseBurstInjector!.SendBurstAsync(
            hwnd,
            steps,
            paceMs,
            () => IsStopped,
            pulse => SafeRaiseBurstStepPulse(pulse),
            ct);

        InvalidateElementCache();

        var clickedInBurst = steps
            .Take(Math.Max(0, res.ExecutedSteps))
            .Where(s => s.Kind is MouseBurstKind.Click or MouseBurstKind.DoubleClick or MouseBurstKind.RightClick or MouseBurstKind.Drag)
            .Select(s => (s.ScreenX, s.ScreenY))
            .ToList();
        if (clickedInBurst.Count > 0)
            RecordClickedScreenPoints(clickedInBurst);

        bool failed = res.FailedStepIndex.HasValue;
        var thenMode = (targs["then"]?.GetValue<string?>() ?? "elements").Trim().ToLowerInvariant();
        int settleMs = Math.Clamp(targs["settle_ms"]?.GetValue<int?>() ?? 0, 0, 2500);

        bool? screenChanged = null;
        if (beforeThumb is { Length: FrameStuckDetector.FrameLength } && FrameThumbnailCapturer is not null && !res.AbortedByStop)
        {
            int checkWait = settleMs > 0 ? Math.Min(settleMs, 220) : 60;
            await Task.Delay(checkWait, ct);
            if (FrameThumbnailCapturer(hwnd) is { Length: FrameStuckDetector.FrameLength } afterThumb)
                screenChanged = FrameStuckDetector.MeanAbsoluteDiff(beforeThumb, afterThumb) >= 0.4;
        }

        _audit.Log("mcp_mouse_burst_result", new JsonObject
        {
            ["hwnd"] = hwnd,
            ["executedSteps"] = res.ExecutedSteps,
            ["totalSteps"] = steps.Count,
            ["failedStepIndex"] = res.FailedStepIndex,
            ["reason"] = res.Reason,
            ["screenChanged"] = screenChanged
        });

        var summaryObj = new JsonObject
        {
            ["pace"] = "burst",
            ["ok"] = !failed,
            ["executedSteps"] = res.ExecutedSteps,
            ["totalSteps"] = steps.Count,
            ["paceMs"] = paceMs
        };
        if (screenChanged.HasValue)
            summaryObj["screenChanged"] = screenChanged.Value;
        if (res.FailedStepIndex.HasValue)
            summaryObj["failedStepIndex"] = res.FailedStepIndex.Value;
        if (!string.IsNullOrWhiteSpace(res.Reason))
            summaryObj["reason"] = res.Reason;
        if (res.AbortedByFocusChange)
            summaryObj["abortedByFocusChange"] = true;
        if (res.AbortedByStop)
            summaryObj["abortedByStop"] = true;

        var contentArr = new JsonArray();
        string? uiaAfter = null;

        bool shouldObserve = !res.AbortedByStop && (failed || !string.Equals(thenMode, "none", StringComparison.OrdinalIgnoreCase));
        if (shouldObserve)
        {
            int remainingSettle = settleMs - (screenChanged.HasValue ? Math.Min(settleMs, 220) : 0);
            if (!failed && remainingSettle > 0)
                await Task.Delay(remainingSettle, ct);

            string lookShow = thenMode switch
            {
                "changes" => "changes",
                "text" => "text",
                "both" or "image" when _policy.AllowImages || _policy.AllowGuardedVisualFallback => "both",
                _ => "elements"
            };

            try
            {
                var lookResp = await _backend.ForwardRequestAsync("tools/call", new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject
                    {
                        ["window"] = hwnd,
                        ["show"] = lookShow,
                        ["max_elements"] = 45
                    }
                }, new JsonObject { ["internal_mouse_burst_obs"] = true }, ct);

                CacheElementBounds(lookResp);
                var exactRectsAfter = BuildExactRectsSummary(lookResp["result"]?["structuredContent"] as JsonObject);
                var obsText = ExtractTextFromContent(lookResp);
                if (!string.IsNullOrWhiteSpace(obsText))
                {
                    uiaAfter = (obsText.Length > 2600 ? obsText[..2600] + "…" : obsText) + exactRectsAfter;
                    summaryObj["uiaAfter"] = uiaAfter;
                }
                else if (!string.IsNullOrEmpty(exactRectsAfter))
                {
                    uiaAfter = exactRectsAfter.TrimStart();
                    summaryObj["uiaAfter"] = uiaAfter;
                }

                // Preserve any vision image returned by look(show="both") so AnnotateVisionImages stamps it cleanly
                if (lookResp["result"]?["content"] is JsonArray lookContent)
                {
                    foreach (var item in lookContent)
                    {
                        if (item is JsonObject cObj &&
                            string.Equals(cObj["type"]?.GetValue<string?>(), "image", StringComparison.OrdinalIgnoreCase))
                        {
                            contentArr.Add(cObj.DeepClone());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DiagnosticErrorLogger.Shared.Log("McpBridgeServer.MouseBurstPostObserve", ex);
            }
        }

        var textOut = summaryObj.ToJsonString();
        if (!string.IsNullOrWhiteSpace(uiaAfter))
            textOut += $"\n[UIA_AFTER]\n{uiaAfter}";

        contentArr.Insert(0, new JsonObject { ["type"] = "text", ["text"] = textOut });

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode.DeepClone(),
            ["result"] = new JsonObject
            {
                ["isError"] = failed,
                ["content"] = contentArr
            }
        };
    }

    private void RecordTurnTraceError(string toolName, string reason)
    {
        if (_sensitiveState?.IsActive == true) return;
        RecordTurnTraceRaw(new TurnToolTraceEntry(
            ToolName: toolName,
            TargetApp: null,
            AppVersion: null,
            Succeeded: false,
            UsedVisionImage: false,
            UsedMouseBurst: false,
            KeysOrShortcuts: Array.Empty<string>(),
            ActionSteps: Array.Empty<string>(),
            ErrorOrGotcha: reason));
    }

    private void RecordTurnTraceRaw(TurnToolTraceEntry entry)
    {
        if (_sensitiveState?.IsActive == true) return;
        lock (_stateLock)
        {
            if (_turnTrace.Count < 80)
                _turnTrace.Add(entry);
            if (!string.IsNullOrWhiteSpace(entry.TargetApp))
                _lastTurnAppName = entry.TargetApp;
            if (!string.IsNullOrWhiteSpace(entry.AppVersion))
                _lastTurnAppVersion = entry.AppVersion;
        }
    }

    private void RecordTurnTrace(string toolName, JsonObject? targs, JsonObject resp, bool ranNativeBurst)
    {
        if (_sensitiveState?.IsActive == true) return;

        var sc = resp["result"]?["structuredContent"] as JsonObject;
        long targetHwnd = TryGetWindowHwnd(targs) ?? TryGetLong(sc?["hwnd"]) ?? 0;
        string? rawApp = sc?["process"]?.GetValue<string?>() ??
                         sc?["app"]?.GetValue<string?>() ??
                         (toolName.Equals("launch", StringComparison.OrdinalIgnoreCase) ? targs?["app"]?.GetValue<string?>() : null);

        string? normalizedApp = AppMemoryStore.NormalizeAppKey(rawApp);

        // Cache hwnd -> app across turns, and resolve directly from hwnd when act() runs without a prior look()
        if (targetHwnd > 0)
        {
            if (!string.IsNullOrWhiteSpace(normalizedApp))
            {
                lock (_stateLock) _hwndAppNames[targetHwnd] = normalizedApp;
            }
            else
            {
                lock (_stateLock) _hwndAppNames.TryGetValue(targetHwnd, out normalizedApp);
                if (string.IsNullOrWhiteSpace(normalizedApp) && WindowProcessNameResolver?.Invoke(targetHwnd) is string procFromHwnd)
                {
                    normalizedApp = AppMemoryStore.NormalizeAppKey(procFromHwnd);
                    if (!string.IsNullOrWhiteSpace(normalizedApp))
                    {
                        lock (_stateLock) _hwndAppNames[targetHwnd] = normalizedApp;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(normalizedApp) && SafetyPolicy.IsSensitiveWindow(normalizedApp, normalizedApp))
            return;

        string? detectedVer = null;
        if (!string.IsNullOrWhiteSpace(normalizedApp))
        {
            lock (_stateLock)
            {
                if (_checkedAppVersions.TryGetValue(normalizedApp, out var v))
                    detectedVer = v;
            }
        }

        bool hasError = resp["error"] is not null ||
                        (resp["result"]?["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var isErr) && isErr);
        bool usedImage = RequestsImageOutput(targs) ||
                         (resp["result"]?["content"] is JsonArray ca &&
                          ca.OfType<JsonObject>().Any(c => string.Equals(c["type"]?.GetValue<string?>(), "image", StringComparison.OrdinalIgnoreCase)));

        string? gotcha = null;
        var respText = ExtractTextFromContent(resp);
        if (hasError)
        {
            gotcha = resp["error"]?["message"]?.GetValue<string?>() ??
                     (respText.Contains("focus_lost", StringComparison.OrdinalIgnoreCase) ? "focus_lost" :
                      respText.Length > 0 ? respText[..Math.Min(120, respText.Length)] : "tool_error");
        }
        else if (!string.IsNullOrEmpty(respText) && ContainsHandOffText(respText))
        {
            gotcha = "handOff";
        }

        var keys = new List<string>();
        var steps = new List<string>();

        if (toolName.Equals("launch", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(normalizedApp))
        {
            steps.Add($"launch {normalizedApp}");
        }
        else if (toolName.Equals("act", StringComparison.OrdinalIgnoreCase) && targs?["steps"] is JsonArray stepArr)
        {
            if (ranNativeBurst)
            {
                steps.Add($"mouse_burst({stepArr.Count})");
            }
            else
            {
                foreach (var item in stepArr)
                {
                    if (item is not JsonObject st) continue;
                    var kind = st["kind"]?.GetValue<string?>()?.Trim().ToLowerInvariant() ?? "";
                    if (kind == "key")
                    {
                        var k = st["key"]?.GetValue<string?>()?.Trim();
                        if (!string.IsNullOrWhiteSpace(k))
                        {
                            keys.Add(k);
                            steps.Add($"key {k}");
                        }
                    }
                    else if (kind is "click" or "double_click" or "right_click" or "menu" or "select")
                    {
                        // Never record raw typed text/values — only safe verb + control/menu label when short & non-coordinate
                        var label = st["path"]?.GetValue<string?>() ??
                                    (st["selector"] as JsonObject)?["name"]?.GetValue<string?>();
                        if (!string.IsNullOrWhiteSpace(label) && label.Length <= 32)
                            steps.Add($"{kind} \"{label}\"");
                        else
                            steps.Add(kind);
                    }
                    else if (!string.IsNullOrWhiteSpace(kind))
                    {
                        steps.Add(kind);
                    }
                }
            }
        }

        RecordTurnTraceRaw(new TurnToolTraceEntry(
            ToolName: toolName,
            TargetApp: normalizedApp,
            AppVersion: detectedVer,
            Succeeded: !hasError && gotcha is null,
            UsedVisionImage: usedImage,
            UsedMouseBurst: ranNativeBurst,
            KeysOrShortcuts: keys,
            ActionSteps: steps,
            ErrorOrGotcha: gotcha));
    }

    private void SafeRaiseBurstStepPulse(MouseBurstPulse pulse)
    {
        try
        {
            BurstStepPulseRaised?.Invoke(pulse);
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("McpBridgeServer.BurstStepPulseRaised", ex);
        }
    }

    private static void NormalizeActArguments(JsonObject targs)
    {
        if (targs["steps"] is not JsonArray && (targs.ContainsKey("kind") || targs.ContainsKey("action")))
        {
            var single = new JsonObject();
            foreach (var key in new[] { "kind", "action", "target", "selector", "text", "value", "key", "keys", "hotkey", "shortcut", "from", "to", "start", "replace", "submit", "button", "count", "option", "path", "scrollX", "scrollY", "direction", "amount", "delta", "clicks", "notches", "dx", "dy", "ms", "duration_ms", "timeout_ms", "timeoutMs", "expect_color", "expectColor", "color_diff", "colorDiff", "x", "y", "screenshotId", "expect" })
            {
                if (targs.TryGetPropertyValue(key, out var val) && val is not null)
                {
                    single[key] = val.DeepClone();
                    targs.Remove(key);
                }
            }
            targs["steps"] = new JsonArray(single);
        }

        // Strip top-level stray "delta" that some LLMs attach to scroll act() calls
        int? topLevelDelta = TryGetNumericInt(targs["delta"]);
        targs.Remove("delta");

        if (targs["steps"] is not JsonArray steps) return;

        var normalized = new JsonArray();
        for (int idx = 0; idx < steps.Count; idx++)
        {
            var item = steps[idx];
            if (item is not JsonObject st)
            {
                normalized.Add(item?.DeepClone());
                continue;
            }

            var s = (JsonObject)st.DeepClone();
            if (!s.ContainsKey("kind") && s["action"]?.GetValue<string?>() is string actName)
            {
                s["kind"] = actName.ToLowerInvariant() switch
                {
                    "type" => "typeText",
                    "press" or "hotkey" or "shortcut" => "key",
                    "doubleclick" or "dblclick" => "double_click",
                    "rightclick" => "right_click",
                    _ => actName
                };
                s.Remove("action");
            }

            var kindLower = s["kind"]?.GetValue<string?>()?.Trim().ToLowerInvariant() ?? "";

            // Collapse mouse_down -> mouse_move... -> mouse_up chains into valid drag steps
            if (kindLower == "mouse_down" && TryExtractStepPoint(s, out int downX, out int downY))
            {
                int prevX = downX, prevY = downY;
                int j = idx + 1;
                while (j < steps.Count && steps[j] is JsonObject nextObj)
                {
                    var nk = (nextObj["kind"]?.GetValue<string?>() ?? nextObj["action"]?.GetValue<string?>() ?? "").Trim().ToLowerInvariant();
                    if (nk is "mouse_move" or "move")
                    {
                        if (TryExtractStepPoint(nextObj, out int mx, out int my) && (mx != prevX || my != prevY))
                        {
                            normalized.Add(new JsonObject
                            {
                                ["kind"] = "drag",
                                ["from"] = new JsonObject { ["x"] = prevX, ["y"] = prevY },
                                ["to"] = new JsonObject { ["x"] = mx, ["y"] = my }
                            });
                            prevX = mx;
                            prevY = my;
                        }
                        j++;
                    }
                    else if (nk == "mouse_up")
                    {
                        if (TryExtractStepPoint(nextObj, out int ux, out int uy) && (ux != prevX || uy != prevY))
                        {
                            normalized.Add(new JsonObject
                            {
                                ["kind"] = "drag",
                                ["from"] = new JsonObject { ["x"] = prevX, ["y"] = prevY },
                                ["to"] = new JsonObject { ["x"] = ux, ["y"] = uy }
                            });
                        }
                        j++;
                        break;
                    }
                    else
                    {
                        break;
                    }
                }
                idx = j - 1;
                continue;
            }

            if (kindLower is "hotkey" or "shortcut" or "press")
            {
                s["kind"] = "key";
                kindLower = "key";
            }

            if (kindLower == "key")
            {
                if (s["key"] is null)
                {
                    var alias = s["keys"]?.GetValue<string?>() ??
                                s["hotkey"]?.GetValue<string?>() ??
                                s["shortcut"]?.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(alias))
                        s["key"] = alias;
                }
                s.Remove("keys");
                s.Remove("hotkey");
                s.Remove("shortcut");
            }
            else if (kindLower == "drag")
            {
                NormalizeDragStep(s);
            }
            else if (kindLower == "scroll")
            {
                NormalizeScrollStep(s, topLevelDelta);
            }

            if (s["key"]?.GetValue<string?>() is string keyName)
            {
                s["key"] = keyName.Trim().ToLowerInvariant() switch
                {
                    "return" or "enter" => "enter",
                    "escape" => "esc",
                    "del" => "delete",
                    var k => k
                };
            }

            bool hasSubmit = s["submit"] is JsonValue sv && sv.TryGetValue<bool>(out var sub) && sub;
            s.Remove("submit");
            normalized.Add(s);

            if (hasSubmit)
            {
                var enterStep = new JsonObject { ["kind"] = "key", ["key"] = "enter" };
                if (s["target"] is not null) enterStep["target"] = s["target"]!.DeepClone();
                else if (s["selector"] is not null) enterStep["selector"] = s["selector"]!.DeepClone();
                normalized.Add(enterStep);
            }
        }

        // Strip redundant selector/target on repeated consecutive key steps so NexusWindows sends rapid keystrokes
        // directly to the already-focused element without re-walking the UIA tree on every key.
        string? lastTargetKey = null;
        string? prevKind = null;
        for (int i = 0; i < normalized.Count; i++)
        {
            if (normalized[i] is not JsonObject stepObj) continue;
            var kind = stepObj["kind"]?.GetValue<string?>()?.ToLowerInvariant();
            var tKey = stepObj["selector"]?.ToJsonString() ?? stepObj["target"]?.ToJsonString();

            if (i > 0 && kind == "key" && !string.IsNullOrEmpty(tKey) && tKey == lastTargetKey &&
                (prevKind is "key" or "click" or "focus" || normalized.Count >= 3))
            {
                stepObj.Remove("selector");
                stepObj.Remove("target");
            }

            if (!string.IsNullOrEmpty(tKey))
                lastTargetKey = tKey;
            prevKind = kind;
        }

        targs["steps"] = normalized;
    }

    private static void NormalizeDragStep(JsonObject s)
    {
        if (TryExtractJsonPoint(s["from"], out int fx, out int fy))
        {
            s["from"] = new JsonObject { ["x"] = fx, ["y"] = fy };
        }
        else if (TryExtractJsonPoint(s["start"], out fx, out fy) || TryExtractStepPoint(s, out fx, out fy))
        {
            s["from"] = new JsonObject { ["x"] = fx, ["y"] = fy };
            s.Remove("target");
            s.Remove("start");
            s.Remove("x");
            s.Remove("y");
        }

        if (TryExtractJsonPoint(s["to"], out int tx, out int ty))
        {
            s["to"] = new JsonObject { ["x"] = tx, ["y"] = ty };
        }
    }

    private static void NormalizeScrollStep(JsonObject s, int? topLevelDelta)
    {
        var dir = s["direction"]?.GetValue<string?>()?.Trim().ToLowerInvariant();
        int? mag = TryGetNumericInt(s["amount"]) ??
                   TryGetNumericInt(s["clicks"]) ??
                   TryGetNumericInt(s["notches"]) ??
                   TryGetNumericInt(s["delta"]) ??
                   topLevelDelta;
        int? dx = TryGetNumericInt(s["dx"]);
        int? dy = TryGetNumericInt(s["dy"]);

        if (s["scrollY"] is null && s["scrollX"] is null)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                int amount = Math.Clamp(Math.Abs(mag ?? 5), 1, 25);
                switch (dir)
                {
                    case "down":
                        s["scrollY"] = amount;
                        break;
                    case "up":
                        s["scrollY"] = -amount;
                        break;
                    case "right":
                        s["scrollX"] = amount;
                        break;
                    case "left":
                        s["scrollX"] = -amount;
                        break;
                }
            }
            else if (dy.HasValue || dx.HasValue)
            {
                if (dy.HasValue && dy.Value != 0) s["scrollY"] = dy.Value;
                if (dx.HasValue && dx.Value != 0) s["scrollX"] = dx.Value;
            }
            else if (mag.HasValue && mag.Value != 0)
            {
                // Positive delta or negative delta: Nexus uses scrollY > 0 down, < 0 up.
                // Common LLM calls send delta=-5 expecting scroll down -> invert negative bare delta when no direction was specified
                s["scrollY"] = mag.Value < 0 ? -mag.Value : mag.Value;
            }
        }

        // Remove non-schema scroll aliases so NexusWindows ("additionalProperties": false) accepts the step cleanly
        s.Remove("direction");
        s.Remove("amount");
        s.Remove("delta");
        s.Remove("clicks");
        s.Remove("notches");
        s.Remove("dx");
        s.Remove("dy");
    }

    private void FilterSensitiveWindows(JsonObject resp)
    {
        if (resp["result"]?["structuredContent"]?["windows"] is not JsonArray wins) return;
        var clean = new JsonArray();
        foreach (var w in wins)
        {
            if (w is not JsonObject obj) continue;
            var title = obj["title"]?.GetValue<string?>();
            var proc = obj["process"]?.GetValue<string?>();
            var hwndStr = obj["hwnd"]?.ToJsonString().Trim('"');
            var idStr = obj["id"]?.ToJsonString().Trim('"');

            if (SafetyPolicy.IsSensitiveWindow(title, proc))
            {
                lock (_stateLock)
                {
                    if (!string.IsNullOrWhiteSpace(hwndStr)) _sensitiveWindowIds.Add(hwndStr);
                    if (!string.IsNullOrWhiteSpace(idStr)) _sensitiveWindowIds.Add(idStr);
                }
                continue;
            }

            bool hidden = obj["hidden"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h;
            int width = obj["width"]?.GetValue<int?>() ?? 1;
            int height = obj["height"]?.GetValue<int?>() ?? 1;
            if (hidden || width <= 0 || height <= 0) continue;

            var compact = new JsonObject();
            foreach (var key in new[] { "id", "hwnd", "app", "title", "process", "minimized", "maximized", "foreground", "dialogOf" })
            {
                if (obj.TryGetPropertyValue(key, out var val) && val is not null)
                    compact[key] = val.DeepClone();
            }
            clean.Add(compact);
        }
        resp["result"]!["structuredContent"]!["windows"] = clean;
        resp["result"]!["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = new JsonObject { ["windows"] = clean.DeepClone() }.ToJsonString()
        });
    }

    private bool CheckActOcclusion(JsonObject? targs, out string error)
    {
        error = "";
        if (ElementFromPointResolver is null || targs is null) return false;
        if (targs["steps"] is not JsonArray steps) return false;

        foreach (var item in steps)
        {
            if (item is not JsonObject step) continue;
            var kind = step["kind"]?.GetValue<string?>()?.ToLowerInvariant() ?? "";
            if (kind is not ("click" or "double_click" or "right_click")) continue;

            var target = step["target"]?.ToJsonString()?.Trim('"') ?? "";
            if (string.IsNullOrWhiteSpace(target)) continue;

            (int X, int Y, int W, int H) rect;
            (string Name, string Role) meta;
            bool hasBounds;
            bool hasMeta;
            lock (_stateLock)
            {
                hasBounds = _lastElementBounds.TryGetValue(target, out rect);
                hasMeta = _lastElementMeta.TryGetValue(target, out meta);
            }

            if (!hasBounds || !hasMeta || rect.W <= 0 || rect.H <= 0) continue;

            int cx = rect.X + (rect.W / 2);
            int cy = rect.Y + (rect.H / 2);
            var hit = ElementFromPointResolver(cx, cy);
            if (hit is not { } actual) continue;

            if (!ViewportGuard.IsOcclusionMatch(meta.Name, meta.Role, actual.Name, actual.ControlType))
            {
                error = $"Target '{meta.Name}' ({meta.Role}) at ({cx},{cy}) is occluded by '{actual.Name}' ({actual.ControlType}). Scroll it cleanly into view and call look again.";
                return true;
            }
        }
        return false;
    }

    private void CacheElementBounds(JsonObject resp)
    {
        var sc = resp["result"]?["structuredContent"] as JsonObject;
        if (sc is null) return;

        lock (_stateLock)
        {
            _lastElementBounds.Clear();
            _lastElementMeta.Clear();
            _elementCacheGeneration++;

            PixelRect windowRect = default;
            if (TryGetLong(sc["hwnd"]) is long winHwnd && winHwnd > 0 && TryParseBounds(sc["frame"], out var winRect))
            {
                _lastElementBounds[$"hwnd:{winHwnd}"] = winRect;
                windowRect = PixelRect.FromBounds(winRect.X, winRect.Y, winRect.W, winRect.H);
            }

            if (sc["elements"] is not JsonArray elems) return;

            // Detect DocumentControl viewport so scrolled-under web links overlapping
            // browser chrome (tabs / address bar / bookmarks bar) are excluded from the click cache.
            PixelRect documentRect = default;
            var documentIndices = new HashSet<int>();
            foreach (var el in elems)
            {
                if (el is not JsonObject obj) continue;
                var role = obj["role"]?.GetValue<string?>() ?? "";
                if (role.Equals("document", StringComparison.OrdinalIgnoreCase) ||
                    role.Equals("documentcontrol", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseBounds(obj["bounds"], out var dRect))
                    {
                        documentRect = PixelRect.FromBounds(dRect.X, dRect.Y, dRect.W, dRect.H);
                        if (obj["index"]?.GetValue<int?>() is int dIdx)
                            documentIndices.Add(dIdx);
                    }
                }
            }

            if (documentIndices.Count > 0)
            {
                bool added;
                do
                {
                    added = false;
                    foreach (var el in elems)
                    {
                        if (el is not JsonObject obj) continue;
                        if (obj["index"]?.GetValue<int?>() is int idx &&
                            obj["parent"]?.GetValue<int?>() is int pIdx &&
                            documentIndices.Contains(pIdx) &&
                            documentIndices.Add(idx))
                        {
                            added = true;
                        }
                    }
                } while (added);
            }

            var viewport = !documentRect.IsEmpty
                ? ViewportGuard.Intersect(windowRect.IsEmpty ? documentRect : windowRect, documentRect)
                : default;

            foreach (var el in elems)
            {
                if (el is not JsonObject obj) continue;
                if (!TryParseBounds(obj["bounds"] ?? obj["rect"] ?? obj["bbox"] ?? obj, out var rect)) continue;

                int? idxNum = obj["index"]?.GetValue<int?>();
                if (!viewport.IsEmpty && idxNum.HasValue && documentIndices.Contains(idxNum.Value))
                {
                    var elRect = PixelRect.FromBounds(rect.X, rect.Y, rect.W, rect.H);
                    if (!ViewportGuard.IsElementVisibleInViewport(elRect, viewport))
                        continue;
                }

                var role = obj["role"]?.GetValue<string?>() ?? "";
                var name = obj["name"]?.GetValue<string?>() ?? "";
                var meta = (name, role);

                var idx = obj["index"]?.ToJsonString();
                if (!string.IsNullOrWhiteSpace(idx))
                {
                    _lastElementBounds[$"[{idx}]"] = rect;
                    _lastElementBounds[idx] = rect;
                    _lastElementMeta[$"[{idx}]"] = meta;
                    _lastElementMeta[idx] = meta;
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    _lastElementBounds.TryAdd(name, rect);
                    _lastElementMeta.TryAdd(name, meta);
                }

                var autoId = obj["automationId"]?.GetValue<string?>();
                if (!string.IsNullOrWhiteSpace(autoId))
                {
                    _lastElementBounds.TryAdd(autoId, rect);
                    _lastElementMeta.TryAdd(autoId, meta);
                }
            }
        }
    }

    private static bool TryParseBounds(JsonNode? node, out (int X, int Y, int W, int H) rect)
    {
        rect = default;
        if (node is JsonArray arr && arr.Count >= 4)
        {
            int? x = arr[0]?.GetValue<int?>();
            int? y = arr[1]?.GetValue<int?>();
            int? w = arr[2]?.GetValue<int?>();
            int? h = arr[3]?.GetValue<int?>();
            if (x is int ix && y is int iy && w is int iw && h is int ih && iw > 0 && ih > 0)
            {
                rect = (ix, iy, iw, ih);
                return true;
            }
        }
        else if (node is JsonObject b)
        {
            int? x = b["x"]?.GetValue<int?>();
            int? y = b["y"]?.GetValue<int?>();
            int? w = b["width"]?.GetValue<int?>();
            int? h = b["height"]?.GetValue<int?>();
            if (x is int ix && y is int iy && w is int iw && h is int ih && iw > 0 && ih > 0)
            {
                rect = (ix, iy, iw, ih);
                return true;
            }
        }
        return false;
    }

    private int NextTurnStep()
    {
        lock (_stateLock)
        {
            return ++_turnStepNumber;
        }
    }

    private void SafeRaiseOverlayIntent(OverlayIntent intent)
    {
        try
        {
            OverlayIntentRaised?.Invoke(intent);
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("McpBridgeServer.OverlayIntentRaised", ex);
        }
    }

    private void EmitOverlayForTool(string tname, JsonObject? args)
    {
        if (tname.Equals("look", StringComparison.OrdinalIgnoreCase))
        {
            if (RequestsImageOutput(args) &&
                TryGetWindowHwnd(args) is long lhwnd &&
                WindowRectResolver?.Invoke(lhwnd) is { W: > 0, H: > 0 } lrect)
            {
                int step = NextTurnStep();
                SafeRaiseOverlayIntent(new OverlayIntent(
                    "vision scan",
                    lrect.X,
                    lrect.Y,
                    lrect.W,
                    lrect.H,
                    ControlType: null,
                    StepNumber: step,
                    Verb: "vision",
                    Mood: CursorMood.Vision));
            }
            return;
        }

        if (tname.Equals("window", StringComparison.OrdinalIgnoreCase))
        {
            if (TryGetWindowHwnd(args) is long whwnd &&
                WindowRectResolver?.Invoke(whwnd) is { W: > 0, H: > 0 } wrect)
            {
                var action = args?["action"]?.GetValue<string?>() ?? "manage";
                int step = NextTurnStep();
                SafeRaiseOverlayIntent(new OverlayIntent(
                    $"Window {action}",
                    wrect.X,
                    wrect.Y,
                    wrect.W,
                    wrect.H,
                    StepNumber: step,
                    Verb: action,
                    Mood: CursorMood.Acting));
            }
            return;
        }
        if (!tname.Equals("act", StringComparison.OrdinalIgnoreCase)) return;

        var steps = args?["steps"] as JsonArray;
        var first = steps?.FirstOrDefault() as JsonObject;
        var kind = first?["kind"]?.GetValue<string?>() ?? first?["action"]?.GetValue<string?>() ?? "act";
        var target = first?["target"]?.ToJsonString()?.Trim('"') ?? "";
        var typedText = first?["text"]?.GetValue<string?>();

        string verb = kind.ToLowerInvariant() switch
        {
            "typetext" or "type" => "type",
            "double_click" => "double-click",
            "right_click" => "right-click",
            _ => kind
        };

        string? controlType = null;
        string? cachedName = null;
        if (!string.IsNullOrWhiteSpace(target))
        {
            lock (_stateLock)
            {
                if (_lastElementMeta.TryGetValue(target, out var meta))
                {
                    cachedName = meta.Name;
                    controlType = meta.Role;
                }
            }
        }

        var label = !string.IsNullOrWhiteSpace(typedText)
            ? (typedText.Length > 28 ? typedText[..28] + "…" : typedText)
            : !string.IsNullOrWhiteSpace(cachedName)
                ? (cachedName.Length > 28 ? cachedName[..28] + "…" : cachedName)
                : !string.IsNullOrWhiteSpace(target)
                    ? target
                    : verb;

        if (TryResolveActRect(args, first, target, out var rect) && rect.W > 0 && rect.H > 0)
        {
            int step = NextTurnStep();
            var mood = _sensitiveState?.IsActive == true ? CursorMood.Sensitive : CursorMood.Acting;
            SafeRaiseOverlayIntent(new OverlayIntent(
                label,
                rect.X,
                rect.Y,
                rect.W,
                rect.H,
                ControlType: controlType,
                StepNumber: step,
                Verb: verb,
                Mood: mood,
                LiveTypedText: typedText));
        }
    }

    private bool TryResolveActRect(JsonObject? args, JsonObject? first, string target, out (int X, int Y, int W, int H) rect)
    {
        rect = default;
        if (first is null) return false;

        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(target) && _lastElementBounds.TryGetValue(target, out rect))
                return true;

            if (first["selector"] is JsonObject sel)
            {
                var aid = sel["automationId"]?.GetValue<string?>();
                if (!string.IsNullOrWhiteSpace(aid) && _lastElementBounds.TryGetValue(aid, out rect))
                    return true;
                var sname = sel["name"]?.GetValue<string?>();
                if (!string.IsNullOrWhiteSpace(sname) && _lastElementBounds.TryGetValue(sname, out rect))
                    return true;
            }
        }

        if (first["x"]?.GetValue<int?>() is int px && first["y"]?.GetValue<int?>() is int py)
        {
            rect = (Math.Max(0, px - 24), Math.Max(0, py - 24), 48, 48);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(target) && target.Contains(','))
        {
            var parts = target.Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out int tx) && int.TryParse(parts[1].Trim(), out int ty))
            {
                var (ox, oy) = TryGetWindowHwnd(args) is long thwnd ? ResolveWindowOrigin(thwnd) : (0, 0);
                int sx = ox + tx;
                int sy = oy + ty;
                rect = (Math.Max(0, sx - 24), Math.Max(0, sy - 24), 48, 48);
                return true;
            }
        }

        if (TryGetWindowHwnd(args) is long hwnd)
        {
            if (WindowRectResolver?.Invoke(hwnd) is { W: > 0, H: > 0 } wrect)
            {
                rect = wrect;
                return true;
            }
            lock (_stateLock)
            {
                if (_lastElementBounds.TryGetValue($"hwnd:{hwnd}", out rect))
                    return true;
            }
        }

        return false;
    }

    private static long? TryGetWindowHwnd(JsonObject? args)
    {
        if (args is null) return null;
        return TryGetLong(args["hwnd"]) ?? TryGetLong(args["window"]);
    }

    private static long? TryGetLong(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<long>(out var l)) return l;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        return null;
    }

    private async Task<JsonObject> HandleKeyBurstAsync(JsonNode idNode, JsonObject? targs, CancellationToken ct)
    {
        if (_keyBurstInjector is null)
            return ErrorResp(idNode, -32601, "key_burst injector is not enabled in this mode.");

        long hwnd = TryGetWindowHwnd(targs) ?? 0;
        var keys = (targs?["keys"] as JsonArray)?
            .Select(k => k?.GetValue<string?>()?.Trim() ?? "")
            .Where(s => s.Length > 0)
            .ToList() ?? new List<string>();
        int delayMs = Math.Clamp(targs?["delay_ms"]?.GetValue<int?>() ?? 65, 40, 250);
        bool stopOnStall = targs?["stop_on_stall"]?.GetValue<bool?>() ?? (keys.Count >= 4 && FrameThumbnailCapturer is not null);
        var stopOnText = targs?["stop_on_text"]?.GetValue<string?>();

        if (WindowRectResolver?.Invoke(hwnd) is { W: > 0, H: > 0 } wrect)
            SafeRaiseOverlayIntent(new OverlayIntent($"key_burst ({keys.Count} keys)", wrect.X, wrect.Y, wrect.W, wrect.H, StepNumber: NextTurnStep(), Verb: "key", Mood: CursorMood.Acting));

        _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "key_burst", ["hwnd"] = hwnd, ["count"] = keys.Count, ["delay_ms"] = delayMs, ["stop_on_stall"] = stopOnStall });

        int totalSent = 0;
        bool focusAborted = false;
        bool stopAborted = false;
        string? stoppedBy = null;

        if (stopOnStall && FrameThumbnailCapturer is not null && keys.Count >= 4)
        {
            var stuck = new FrameStuckDetector(diffThreshold: 1.5, stuckAfterCount: 2);
            if (FrameThumbnailCapturer(hwnd) is { Length: FrameStuckDetector.FrameLength } baseThumb)
                stuck.RecordAction(baseThumb);

            const int chunkSize = 2;
            for (int offset = 0; offset < keys.Count; offset += chunkSize)
            {
                var slice = keys.Skip(offset).Take(chunkSize).ToList();
                var res = await _keyBurstInjector.SendBurstAsync(hwnd, slice, delayMs, () => IsStopped, ct);
                totalSent += res.KeysSent;
                if (!string.IsNullOrWhiteSpace(res.Error))
                    return ErrorResp(idNode, -32003, res.Error);
                if (res.AbortedByStop) { stopAborted = true; stoppedBy = "estop"; break; }
                if (res.AbortedByFocusChange) { focusAborted = true; stoppedBy = "focus_lost"; break; }

                if (FrameThumbnailCapturer(hwnd) is { Length: FrameStuckDetector.FrameLength } afterThumb &&
                    stuck.RecordAction(afterThumb))
                {
                    stoppedBy = "stall";
                    break;
                }
            }
        }
        else
        {
            var res = await _keyBurstInjector.SendBurstAsync(hwnd, keys, delayMs, () => IsStopped, ct);
            totalSent = res.KeysSent;
            focusAborted = res.AbortedByFocusChange;
            stopAborted = res.AbortedByStop;
            if (!string.IsNullOrWhiteSpace(res.Error))
                return ErrorResp(idNode, -32003, res.Error);
        }

        InvalidateElementCache();

        var stopTag = string.IsNullOrWhiteSpace(stoppedBy) ? "" : $" stoppedBy={stoppedBy}";
        var summary = $"key_burst: sent={totalSent}/{keys.Count} focusAborted={focusAborted} stopAborted={stopAborted}{stopTag}";
        RecordTurnTraceRaw(new TurnToolTraceEntry(
            ToolName: "key_burst",
            TargetApp: null,
            AppVersion: null,
            Succeeded: totalSent > 0 && !focusAborted && !stopAborted,
            UsedVisionImage: false,
            UsedMouseBurst: false,
            KeysOrShortcuts: Array.Empty<string>(),
            ActionSteps: [$"key_burst({totalSent})"],
            ErrorOrGotcha: stoppedBy is "stall" or "focus_lost" ? stoppedBy : null));

        bool observeAfter = targs?["observe_after"]?.GetValue<bool?>() == true ||
                            targs?["within"] is not null ||
                            !string.IsNullOrWhiteSpace(targs?["query"]?.GetValue<string?>()) ||
                            !string.IsNullOrWhiteSpace(stopOnText) ||
                            stoppedBy == "stall";

        if (observeAfter && !stopAborted && !focusAborted && hwnd > 0)
        {
            var lookArgs = new JsonObject
            {
                ["window"] = hwnd,
                ["show"] = "elements",
                ["max_elements"] = Math.Clamp(targs?["max_elements"]?.GetValue<int?>() ?? 35, 10, 60)
            };
            if (TryGetInt(targs?["within"]) is int withinIdx && withinIdx > 0)
                lookArgs["within"] = withinIdx;
            if (targs?["query"]?.GetValue<string?>() is string q && !string.IsNullOrWhiteSpace(q))
                lookArgs["query"] = q;

            var lookResp = await _backend.ForwardRequestAsync("tools/call", new JsonObject
            {
                ["name"] = "look",
                ["arguments"] = lookArgs
            }, new JsonObject { ["internal_burst_obs"] = true }, ct);

            CacheElementBounds(lookResp);
            var obsText = ExtractTextFromContent(lookResp);
            if (!string.IsNullOrWhiteSpace(stopOnText) &&
                obsText.Contains(stopOnText, StringComparison.OrdinalIgnoreCase))
            {
                summary += $" matchedStopText=\"{stopOnText}\"";
            }
            if (!string.IsNullOrWhiteSpace(obsText))
            {
                var trimmed = obsText.Length > 2400 ? obsText[..2400] + "…" : obsText;
                return TextContentResp(idNode, $"{summary}\n[UIA_AFTER]\n{trimmed}");
            }
        }

        return TextContentResp(idNode, summary);
    }

    private async Task<JsonObject> HandleRepeatUntilAsync(JsonNode idNode, JsonObject? targs, CancellationToken ct)
    {
        if (_keyBurstInjector is null)
            return ErrorResp(idNode, -32601, "repeat_until injector is not enabled in this mode.");

        long hwnd = TryGetWindowHwnd(targs) ?? 0;
        var keys = (targs?["keys"] as JsonArray)?
            .Select(k => k?.GetValue<string?>()?.Trim() ?? "")
            .Where(s => s.Length > 0)
            .ToList() ?? new List<string>();
        var query = targs?["query"]?.GetValue<string?>() ?? "";
        var untilContains = targs?["until_contains"]?.GetValue<string?>();
        double? untilNumberGte = TryGetDouble(targs?["until_number_gte"]);
        int maxRounds = Math.Clamp(targs?["max_rounds"]?.GetValue<int?>() ?? 6, 1, 12);
        int delayMs = Math.Clamp(targs?["delay_ms"]?.GetValue<int?>() ?? 65, 40, 250);
        int maxSeconds = Math.Clamp(targs?["max_seconds"]?.GetValue<int?>() ?? 15, 2, 20);

        if (WindowRectResolver?.Invoke(hwnd) is { W: > 0, H: > 0 } wrect)
            OverlayIntentRaised?.Invoke(new OverlayIntent($"repeat_until ({query})", wrect.X, wrect.Y, wrect.W, wrect.H));

        _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "repeat_until", ["hwnd"] = hwnd, ["query"] = query, ["max_rounds"] = maxRounds });

        var sw = Stopwatch.StartNew();
        int rounds = 0;
        int totalKeys = 0;
        string status = "max_rounds";
        string lastText = "";
        string? prevNormalized = null;
        int unchangedCount = 0;
        var frameStuck = new FrameStuckDetector(diffThreshold: 1.5, stuckAfterCount: 2);
        if (FrameThumbnailCapturer is not null && FrameThumbnailCapturer(hwnd) is { Length: FrameStuckDetector.FrameLength } baselineThumb)
            frameStuck.RecordAction(baselineThumb);

        while (rounds < maxRounds && sw.Elapsed.TotalSeconds < maxSeconds && !ct.IsCancellationRequested)
        {
            if (IsStopped)
            {
                status = "aborted_stop";
                break;
            }

            rounds++;
            var burst = await _keyBurstInjector.SendBurstAsync(hwnd, keys, delayMs, () => IsStopped, ct);
            InvalidateElementCache();
            totalKeys += burst.KeysSent;
            if (burst.AbortedByStop)
            {
                status = "aborted_stop";
                break;
            }
            if (burst.AbortedByFocusChange)
            {
                status = "aborted_focus";
                break;
            }

            var lookResp = await _backend.ForwardRequestAsync("tools/call", new JsonObject
            {
                ["name"] = "look",
                ["arguments"] = new JsonObject
                {
                    ["window"] = hwnd,
                    ["show"] = "elements",
                    ["query"] = query,
                    ["max_elements"] = 15
                }
            }, new JsonObject { ["internal_repeat"] = rounds }, ct);

            lastText = ExtractTextFromContent(lookResp);
            if (!string.IsNullOrWhiteSpace(untilContains) &&
                lastText.Contains(untilContains, StringComparison.OrdinalIgnoreCase))
            {
                status = "matched_contains";
                break;
            }

            if (untilNumberGte.HasValue && HasNumberAtLeast(lastText, untilNumberGte.Value))
            {
                status = "matched_number";
                break;
            }

            var norm = Regex.Replace(lastText, @"\s+", " ").Trim();
            bool uiaChanged = prevNormalized is not null && !string.Equals(norm, prevNormalized, StringComparison.Ordinal);

            if (FrameThumbnailCapturer is not null && FrameThumbnailCapturer(hwnd) is { Length: FrameStuckDetector.FrameLength } postThumb)
            {
                if (frameStuck.RecordAction(postThumb, uiaChanged))
                {
                    status = "stalled_no_pixel_change";
                    break;
                }
            }

            if (prevNormalized is not null && !uiaChanged)
            {
                unchangedCount++;
                if (unchangedCount >= 2)
                {
                    status = "stalled";
                    break;
                }
            }
            else
            {
                unchangedCount = 0;
            }
            prevNormalized = norm;
        }

        if (status == "max_rounds" && sw.Elapsed.TotalSeconds >= maxSeconds)
            status = "timeout";

        var trimmedText = lastText.Length > 1200 ? lastText[..1200] + "…" : lastText;
        return TextContentResp(idNode, $"repeat_until: status={status} rounds={rounds} keysSent={totalKeys} elapsedMs={sw.ElapsedMilliseconds}\n{trimmedText}");
    }

    private static string ExtractTextFromContent(JsonObject resp)
    {
        if (resp["result"]?["content"] is not JsonArray arr) return "";
        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            if (item is JsonObject obj &&
                string.Equals(obj["type"]?.GetValue<string?>(), "text", StringComparison.OrdinalIgnoreCase) &&
                obj["text"]?.GetValue<string?>() is string t)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(t);
            }
        }
        return sb.ToString();
    }

    private static double? TryGetDouble(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<double>(out var d)) return d;
        if (val.TryGetValue<long>(out var l)) return l;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool HasNumberAtLeast(string text, double threshold)
    {
        foreach (Match m in Regex.Matches(text, @"\b\d+(?:\.\d+)?\b"))
        {
            if (double.TryParse(m.Value, System.Globalization.CultureInfo.InvariantCulture, out double val) &&
                val >= threshold)
            {
                return true;
            }
        }
        return false;
    }

    private JsonObject HandleScreenWrite(JsonNode idNode, JsonObject? targs)
    {
        var text = (targs?["text"]?.GetValue<string?>() ?? "").Trim();
        var title = targs?["title"]?.GetValue<string?>()?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = null;

        var rawStyle = targs?["style"]?.GetValue<string?>() ?? targs?["shape"]?.GetValue<string?>();
        var style = OverlayShapeParser.Parse(rawStyle, text, title);

        var defaultBg = style == "minimal" ? "#00000000" : "#F20A0A0C";
        var rawTextColor =
            targs?["text_color"]?.GetValue<string?>() ??
            targs?["textColor"]?.GetValue<string?>() ??
            targs?["font_color"]?.GetValue<string?>() ??
            targs?["fontColor"]?.GetValue<string?>() ??
            targs?["fg_color"]?.GetValue<string?>() ??
            targs?["color"]?.GetValue<string?>();
        var rawBgColor =
            targs?["bg_color"]?.GetValue<string?>() ??
            targs?["bgColor"]?.GetValue<string?>() ??
            targs?["background_color"]?.GetValue<string?>() ??
            targs?["backgroundColor"]?.GetValue<string?>() ??
            targs?["background"]?.GetValue<string?>() ??
            targs?["bg"]?.GetValue<string?>() ??
            targs?["fill"]?.GetValue<string?>();
        var bgColor = OverlayColorParser.ParseHex(rawBgColor, defaultBg);
        var textColor = OverlayColorParser.EnsureReadableContrast(
            OverlayColorParser.ParseHex(rawTextColor, "#F8FAFC"),
            bgColor);
        var borderRaw = targs?["border_color"]?.GetValue<string?>() ?? targs?["borderColor"]?.GetValue<string?>();
        string? borderColor = string.IsNullOrWhiteSpace(borderRaw) ? null : OverlayColorParser.ParseHex(borderRaw, "#38BDF8");

        var defaultSize = style switch
        {
            "card" or "rectangle" or "square" => 20.0,
            "circle" => 22.0,
            "subtitle" => 26.0,
            _ => 34.0
        };
        var fontSize = OverlayFontSizeParser.Parse(targs?["font_size"] ?? targs?["size"], defaultSize);

        var rawPos = Regex.Replace((targs?["position"]?.GetValue<string?>() ?? "").Trim().ToLowerInvariant(), @"[\s\-]+", "_");
        var position = rawPos is "upper_center" or "center" or "top" or "bottom" or "top_left" or "top_right" or "bottom_left" or "bottom_right" or "near_cursor"
            ? rawPos
            : (style == "subtitle" ? "bottom" : "upper_center");

        int? x = TryGetInt(targs?["x"]);
        int? y = TryGetInt(targs?["y"]);
        bool typewriter = targs?["typewriter"] is not JsonValue tv || !tv.TryGetValue<bool>(out var tw) || tw;
        bool persist = targs?["persist"] is JsonValue pv && pv.TryGetValue<bool>(out var pFlag) && pFlag;
        int? rawDuration = TryGetInt(targs?["duration_ms"]);
        int durationMs;
        if (persist)
            durationMs = 0;
        else if (rawDuration.HasValue && rawDuration.Value > 0)
            durationMs = Math.Clamp(rawDuration.Value, 1000, 120000);
        else
            durationMs = style == "card" ? 18000 : 12000; // Smart auto-hide so boxes never stay stuck after a turn ends!

        var cmd = new ScreenWriteCommand(
            text, title, textColor, bgColor, borderColor,
            fontSize, style, position, x, y, typewriter, durationMs);

        _audit.Log("mcp_tool_call", new JsonObject
        {
            ["tool"] = "screen_write",
            ["text"] = text,
            ["style"] = style,
            ["textColor"] = textColor,
            ["bgColor"] = bgColor,
            ["fontSize"] = fontSize
        });
        ScreenWriteRequested?.Invoke(cmd);
        return TextContentResp(idNode, $"Displayed on screen (style={style}, textColor={textColor}, bgColor={bgColor}, fontSize={fontSize:0}, position={position}, typewriter={typewriter}).");
    }

    private JsonObject HandleScreenClear(JsonNode idNode, JsonObject? targs)
    {
        bool includeCursor = targs?["include_cursor"] is JsonValue cv && cv.TryGetValue<bool>(out var inc) && inc;
        _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "screen_clear", ["includeCursor"] = includeCursor });
        ScreenClearRequested?.Invoke(new ScreenClearCommand(includeCursor));
        return TextContentResp(idNode, includeCursor ? "Cleared on-screen text and hid pilot cursor." : "Cleared on-screen text.");
    }

    private JsonObject HandlePilotCursor(JsonNode idNode, JsonObject? targs, SensitiveScope? sensitiveScope)
    {
        var action = (targs?["action"]?.GetValue<string?>() ?? "move").Trim().ToLowerInvariant();
        if (action == "hide")
        {
            var hideCmd = new PilotCursorCommand("hide", 0, 0, "#38BDF8", null, 200, 0);
            _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "pilot_cursor", ["action"] = "hide" });
            PilotCursorRequested?.Invoke(hideCmd);
            return TextContentResp(idNode, "Pilot ghost cursor hidden.");
        }

        int? x = TryGetInt(targs?["x"]);
        int? y = TryGetInt(targs?["y"]);
        var target = targs?["target"]?.ToJsonString().Trim('"');

        if ((!x.HasValue || !y.HasValue) && !string.IsNullOrWhiteSpace(target))
        {
            (int X, int Y, int W, int H) rect;
            bool found;
            lock (_stateLock)
            {
                found = _lastElementBounds.TryGetValue(target, out rect) ||
                        _lastElementBounds.TryGetValue($"[{target.Trim('[', ']')}]", out rect);
            }
            if (!found)
                return ErrorResp(idNode, -32602, $"Could not resolve pilot_cursor target '{target}' from last look. Pass numeric x and y or call look first.");
            x = rect.X + rect.W / 2;
            y = rect.Y + rect.H / 2;
        }

        if (!x.HasValue || !y.HasValue)
            return ErrorResp(idNode, -32602, "pilot_cursor requires numeric x and y or a valid target from look.");

        if (sensitiveScope is not null && !sensitiveScope.Rect.ContainsPoint(x.Value, y.Value))
            return ErrorResp(idNode, -32010, "scope_expansion_required: pilot_cursor target is outside the approved Sensitive Session region.");

        var color = OverlayColorParser.ParseHex(targs?["color"]?.GetValue<string?>(), "#38BDF8");
        var label = targs?["label"]?.GetValue<string?>()?.Trim();
        if (string.IsNullOrWhiteSpace(label)) label = null;
        int speedMs = Math.Clamp(TryGetInt(targs?["speed_ms"]) ?? 320, 80, 1500);
        int durationMs = TryGetInt(targs?["duration_ms"]) ?? 0;
        if (durationMs > 0) durationMs = Math.Clamp(durationMs, 1000, 120000);
        else durationMs = 0;

        var cmd = new PilotCursorCommand(action, x.Value, y.Value, color, label, speedMs, durationMs);
        _audit.Log("mcp_tool_call", new JsonObject
        {
            ["tool"] = "pilot_cursor",
            ["action"] = action,
            ["x"] = x.Value,
            ["y"] = y.Value,
            ["color"] = color
        });
        PilotCursorRequested?.Invoke(cmd);
        return TextContentResp(idNode, $"Pilot cursor {action} -> ({x.Value}, {y.Value}){(label is not null ? $" [{label}]" : "")}.");
    }

    private async Task<JsonObject> HandleSpeakAsync(JsonNode idNode, JsonObject? targs, SensitiveScope? sensitiveScope, CancellationToken ct)
    {
        var text = (targs?["text"]?.GetValue<string?>() ?? "").Trim();
        bool interrupt = targs?["interrupt"] is JsonValue iv && iv.TryGetValue<bool>(out var flag) && flag;
        if (string.IsNullOrWhiteSpace(text))
            return ErrorResp(idNode, -32602, "speak requires a non-empty 'text' string.");

        if (sensitiveScope is not null)
        {
            _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "speak", ["length"] = text.Length, ["sensitive"] = true });
        }
        else
        {
            _audit.Log("mcp_tool_call", new JsonObject { ["tool"] = "speak", ["text"] = text, ["interrupt"] = interrupt });
        }

        SpeakRequested?.Invoke(text, interrupt);
        if (SpeakStartSyncAsync is not null)
        {
            try { await SpeakStartSyncAsync(text, interrupt, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        return TextContentResp(idNode, "Speaking live now (Start-Sync active; continues in background). Proceed with your next action immediately.");
    }

    private static int? TryGetInt(JsonNode? node)
    {
        if (node is not JsonValue val) return null;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (val.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (val.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var p)) return (int)Math.Round(p);
        return null;
    }

    private static JsonObject BuildScreenWriteToolSchema() => new()
    {
        ["name"] = "screen_write",
        ["description"] = "Type or display rich Skydive-style text directly on the user's screen (click-through, capture-excluded). Supports custom font color, background color, font size, position, typewriter animation, Arabic/English RTL, and card mode for multi-line explanations or scripts.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("text"),
            ["properties"] = new JsonObject
            {
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Text to type/display on screen (supports Arabic and English, up to 1200 chars)." },
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Optional small accent header above the text (great for step/script explanations)." },
                ["text_color"] = new JsonObject { ["type"] = "string", ["description"] = "Font color name (e.g. red, cyan, white, gold, green, purple) or hex (#EF4444)." },
                ["bg_color"] = new JsonObject { ["type"] = "string", ["description"] = "Background color name (e.g. black, dark, navy, transparent) or hex (#F20A0A0C)." },
                ["border_color"] = new JsonObject { ["type"] = "string", ["description"] = "Optional border highlight color name or hex." },
                ["font_size"] = new JsonObject { ["description"] = "Numeric font size (14..96) or preset: xs, small, medium, large, xl, giant." },
                ["style"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("pill", "card", "box", "rectangle", "square", "circle", "subtitle", "minimal"), ["description"] = "Visual shape: box/rectangle, square, circle, pill (oval), card, subtitle, or minimal." },
                ["shape"] = new JsonObject { ["type"] = "string", ["description"] = "Alias for style (square, rectangle, box, circle, pill, card)." },
                ["position"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("upper_center", "center", "top", "bottom", "top_left", "top_right", "bottom_left", "bottom_right", "near_cursor") },
                ["x"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional explicit screen X coordinate." },
                ["y"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional explicit screen Y coordinate." },
                ["typewriter"] = new JsonObject { ["type"] = "boolean", ["description"] = "Animate typing character-by-character (default true)." },
                ["duration_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Auto-hide after ms (default 18000 for card, 12000 for pill)." },
                ["persist"] = new JsonObject { ["type"] = "boolean", ["description"] = "Set true only if the banner should stay pinned until screen_clear." }
            }
        }
    };

    private static JsonObject BuildScreenClearToolSchema() => new()
    {
        ["name"] = "screen_clear",
        ["description"] = "Clear the on-screen text banner written by screen_write, and optionally hide the pilot ghost cursor.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["include_cursor"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also hide the pilot ghost cursor (default false)." }
            }
        }
    };

    private static JsonObject BuildPilotCursorToolSchema() => new()
    {
        ["name"] = "pilot_cursor",
        ["description"] = "Visibly move, point, circle, pulse, or hide the Pilot's independent glowing ghost mouse cursor anywhere on screen without touching the user's real mouse or calling act.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("move", "point", "circle", "click", "hide") },
                ["x"] = new JsonObject { ["type"] = "integer", ["description"] = "Screen X coordinate in pixels." },
                ["y"] = new JsonObject { ["type"] = "integer", ["description"] = "Screen Y coordinate in pixels." },
                ["target"] = new JsonObject { ["type"] = "string", ["description"] = "Optional element index (e.g. \"[3]\") or name from the last look call." },
                ["label"] = new JsonObject { ["type"] = "string", ["description"] = "Optional short floating badge beside the cursor tip." },
                ["color"] = new JsonObject { ["type"] = "string", ["description"] = "Cursor accent color name or hex (default cyan #38BDF8)." },
                ["speed_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Glide animation duration in ms (80..1500, default 320)." },
                ["duration_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional auto-hide delay in ms (0 = stay visible)." }
            }
        }
    };

    private static JsonObject BuildSpeakToolSchema() => new()
    {
        ["name"] = "speak",
        ["description"] = "Speak a short, punchy English sentence (<= 15 words) aloud LIVE while a task runs. Syncs briefly until audio starts playing (<= 0.7s) then continues in background so your next action happens right as you speak, and automatically supersedes any older unsaid narration.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("text"),
            ["properties"] = new JsonObject
            {
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Short natural spoken sentence (Arabic or English, max 600 chars, no markdown/URLs)." },
                ["interrupt"] = new JsonObject { ["type"] = "boolean", ["description"] = "If true, stops any currently playing speech and speaks this immediately (default false — queues smoothly)." }
            }
        }
    };

    private static JsonObject BuildKeyBurstToolSchema() => new()
    {
        ["name"] = "key_burst",
        ["description"] = "Send a fast focus-guarded sequence of safe navigation/game keys (up, down, left, right, space, tab, pageup, pagedown, home, end, w, a, s, d) directly to a target window (~65ms/key). Pass observe_after=true (optionally with within or query) to receive fresh UIA state in the same call without an extra look round-trip.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("window", "keys"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "integer" },
                ["keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["delay_ms"] = new JsonObject { ["type"] = "integer" },
                ["stop_on_stall"] = new JsonObject { ["type"] = "boolean", ["description"] = "If true (default for >=4 keys), stops the burst early if two consecutive local pixel-diff checks detect no board/screen change." },
                ["stop_on_text"] = new JsonObject { ["type"] = "string", ["description"] = "Optional UIA text condition to flag when checking post-burst state (e.g. 'Game over')." },
                ["observe_after"] = new JsonObject { ["type"] = "boolean", ["description"] = "If true, immediately reads compact UIA elements after the burst and returns them in the same response." },
                ["within"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional UIA container index to scope the post-burst UIA read-back (e.g. game board container)." },
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Optional UIA filter query for post-burst read-back." },
                ["max_elements"] = new JsonObject { ["type"] = "integer", ["description"] = "Max UIA elements returned when observe_after is true (10..60, default 35)." }
            }
        }
    };

    private static JsonObject BuildRepeatUntilToolSchema() => new()
    {
        ["name"] = "repeat_until",
        ["description"] = "Repeat a safe key_burst pattern locally on a window until a narrow look(query=...) matches until_contains or until_number_gte, or stalls/times out. Eliminates extra LLM round-trips.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("window", "keys", "query"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "integer" },
                ["keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["query"] = new JsonObject { ["type"] = "string" },
                ["until_contains"] = new JsonObject { ["type"] = "string" },
                ["until_number_gte"] = new JsonObject { ["type"] = "number" },
                ["max_rounds"] = new JsonObject { ["type"] = "integer" },
                ["delay_ms"] = new JsonObject { ["type"] = "integer" },
                ["max_seconds"] = new JsonObject { ["type"] = "integer" }
            }
        }
    };

    private static JsonObject BuildMemoryReadToolSchema() => new()
    {
        ["name"] = "memory_read",
        ["description"] = "Read relevant saved workflow memory sections for a desktop application.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("app"),
            ["properties"] = new JsonObject
            {
                ["app"] = new JsonObject { ["type"] = "string" },
                ["query"] = new JsonObject { ["type"] = "string" }
            }
        }
    };

    private static JsonObject BuildMemorySaveToolSchema() => new()
    {
        ["name"] = "memory_save",
        ["description"] = "Save a concise verified workflow or recovery rule for a desktop application. Never store secrets.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("app", "workflow", "body"),
            ["properties"] = new JsonObject
            {
                ["app"] = new JsonObject { ["type"] = "string" },
                ["workflow"] = new JsonObject { ["type"] = "string" },
                ["body"] = new JsonObject { ["type"] = "string" },
                ["provenance"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("verified_pc", "researched", "inferred") },
                ["appVersion"] = new JsonObject { ["type"] = "string" }
            }
        }
    };

    private static JsonObject TextContentResp(JsonNode idNode, string text) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode.DeepClone(),
        ["result"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text })
        }
    };

    private bool ValidateAuthLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            var node = JsonNode.Parse(line) as JsonObject;
            var token = node?["auth"]?.GetValue<string?>() ?? "";
            var expectedBytes = Encoding.UTF8.GetBytes(AuthToken);
            var actualBytes = Encoding.UTF8.GetBytes(token);
            return expectedBytes.Length == actualBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
        catch
        {
            return false;
        }
    }

    private static JsonObject ErrorResp(JsonNode idNode, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = idNode.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_acceptTask is not null)
        {
            try { await _acceptTask; } catch { }
        }
        _cts.Dispose();
    }
}

public static class McpStdioBridgeClient
{
    public static async Task<int> RunAsync(int port, string token)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var netStream = tcp.GetStream();
        using var netReader = new StreamReader(netStream, new UTF8Encoding(false), leaveOpen: true);
        await using var netWriter = new StreamWriter(netStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        await netWriter.WriteLineAsync(new JsonObject { ["auth"] = token }.ToJsonString());

        using var cts = new CancellationTokenSource();
        using var stdIn = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        await using var stdOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        var pumpOut = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var line = await netReader.ReadLineAsync(cts.Token);
                    if (line is null) break;
                    await stdOut.WriteLineAsync(line);
                    await stdOut.FlushAsync();
                }
            }
            catch { }
            finally { cts.Cancel(); }
        });

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var line = await stdIn.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                await netWriter.WriteLineAsync(line);
                await netWriter.FlushAsync();
            }
        }
        catch { }
        finally { cts.Cancel(); }

        tcp.Close();
        await pumpOut;
        return 0;
    }
}
