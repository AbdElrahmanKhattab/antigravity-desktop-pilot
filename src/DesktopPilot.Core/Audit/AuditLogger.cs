using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopPilot.Core.Audit;

public sealed class AuditLogger
{
    private static readonly HashSet<string> RedactedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "text", "value", "content", "password", "secret", "token", "apikey", "api_key", "authorization", "cookie"
    };

    private const int SensitiveRingCapacity = 200;
    private readonly string _logDirectory;
    private readonly object _gate = new();
    private readonly Queue<string> _sensitiveRing = new();

    public bool IsSensitiveMode { get; private set; }

    public AuditLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "logs");
        Directory.CreateDirectory(_logDirectory);
    }

    public string LogDirectory => _logDirectory;

    public void BeginSensitiveSession()
    {
        lock (_gate)
        {
            _sensitiveRing.Clear();
            IsSensitiveMode = true;
            WriteDiskLine("sensitive_session_started", null);
        }
    }

    public void EndSensitiveSession(int toolCallCount)
    {
        lock (_gate)
        {
            _sensitiveRing.Clear();
            IsSensitiveMode = false;
            WriteDiskLine("sensitive_session_ended", new JsonObject { ["toolCalls"] = toolCallCount });
        }
    }

    public IReadOnlyList<string> GetSensitiveRingSnapshot()
    {
        lock (_gate) return _sensitiveRing.ToList();
    }

    public void Log(string eventType, JsonObject? payload = null)
    {
        lock (_gate)
        {
            if (IsSensitiveMode)
            {
                if (_sensitiveRing.Count >= SensitiveRingCapacity)
                    _sensitiveRing.Dequeue();
                _sensitiveRing.Enqueue($"{DateTimeOffset.UtcNow:O} | {eventType}");
                return;
            }
            WriteDiskLine(eventType, payload);
        }
    }

    private void WriteDiskLine(string eventType, JsonObject? payload)
    {
        var entry = new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O"),
            ["event"] = eventType,
            ["data"] = payload is null ? null : RedactNode(payload.DeepClone())
        };

        var file = Path.Combine(_logDirectory, $"audit-{DateTimeOffset.UtcNow:yyyy-MM-dd}.jsonl");
        var line = entry.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.AppendAllText(file, line + Environment.NewLine);
    }

    public static JsonNode? RedactNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var kvp in obj)
            {
                if (RedactedKeys.Contains(kvp.Key))
                {
                    var len = kvp.Value?.ToJsonString().Length ?? 0;
                    copy[kvp.Key] = $"<redacted length={len}>";
                }
                else
                {
                    copy[kvp.Key] = RedactNode(kvp.Value?.DeepClone());
                }
            }
            return copy;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
            {
                copy.Add(RedactNode(item?.DeepClone()));
            }
            return copy;
        }
        return node;
    }
}
