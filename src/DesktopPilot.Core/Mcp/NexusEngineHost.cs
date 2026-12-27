using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.Core.Mcp;

public sealed class NexusEngineHost : IAsyncDisposable
{
    private readonly string _exePath;
    private readonly string _stateDir;
    private readonly SemaphoreSlim _rpcLock = new(1, 1);
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private long _nextId = 100;

    public NexusEngineHost(string exePath, string? stateDir = null)
    {
        _exePath = exePath;
        _stateDir = stateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "nexus-state");
    }

    public bool IsRunning => _process is { HasExited: false };

    public async Task StartAndWarmAsync(CancellationToken ct = default)
    {
        if (!SafetyPolicy.VerifyEngineSha256(_exePath))
            throw new InvalidOperationException($"NexusWindows.exe SHA-256 verification failed for '{_exePath}'.");

        Directory.CreateDirectory(_stateDir);
        var psi = new ProcessStartInfo
        {
            FileName = _exePath,
            Arguments = "--mcp --agent antigravity",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            WorkingDirectory = _stateDir
        };
        psi.Environment["NEXUS_SHARED_HOME"] = _stateDir;

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start NexusWindows.exe");
        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
        _ = Task.Run(async () =>
        {
            while (!_process.StandardError.EndOfStream)
            {
                await _process.StandardError.ReadLineAsync();
            }
        });

        // Pre-warm MCP handshake once so agy acp never hits context deadline exceeded
        var initReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "DesktopPilot", ["version"] = "0.1.0" }
            }
        };
        var initResp = await SendRawAsync(initReq, ct);
        if (initResp["error"] is not null)
            throw new InvalidOperationException($"NexusWindows initialize failed: {initResp["error"]}");

        await WriteLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized",
            ["params"] = new JsonObject()
        });
    }

    public async Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default)
    {
        var internalId = Interlocked.Increment(ref _nextId);
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = internalId,
            ["method"] = method
        };
        if (@params is not null) req["params"] = @params.DeepClone();

        var resp = await SendRawAsync(req, ct);
        resp["id"] = clientIdNode?.DeepClone();
        return resp;
    }

    private async Task<JsonObject> SendRawAsync(JsonObject req, CancellationToken ct)
    {
        if (_stdin is null || _stdout is null || _process is null || _process.HasExited)
            throw new InvalidOperationException("NexusWindows engine is not running.");

        await _rpcLock.WaitAsync(ct);
        try
        {
            var expectedId = req["id"]?.ToJsonString();
            await WriteLineAsync(req);

            while (true)
            {
                var line = await _stdout.ReadLineAsync(ct)
                    ?? throw new EndOfStreamException("NexusWindows stdout closed unexpectedly.");
                if (string.IsNullOrWhiteSpace(line)) continue;
                var node = JsonNode.Parse(line) as JsonObject;
                if (node is null) continue;
                if (node["id"]?.ToJsonString() == expectedId)
                    return node;
            }
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    private async Task WriteLineAsync(JsonObject obj)
    {
        var line = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        await _stdin!.WriteLineAsync(line);
        await _stdin.FlushAsync();
    }

    public async ValueTask DisposeAsync()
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
        _rpcLock.Dispose();
    }
}
