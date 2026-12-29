using System.Diagnostics;
using System.Text;

namespace DesktopPilot.Core.Audit;

/// <summary>
/// Writes structured, human-readable runtime error diagnostics to
/// %LOCALAPPDATA%\AntigravityDesktopPilot\logs\errors-yyyy-MM-dd.log
/// pinpointing the exact component, file, method, and line number of every failure.
/// </summary>
public sealed class DiagnosticErrorLogger
{
    private readonly object _lock = new();
    private readonly string _logDirectory;
    private int _errorCount;
    private string? _lastErrorSummary;

    public static DiagnosticErrorLogger Shared { get; set; } = new();

    public string LogDirectory => _logDirectory;
    public int ErrorCount { get { lock (_lock) return _errorCount; } }
    public string? LastErrorSummary { get { lock (_lock) return _lastErrorSummary; } }
    public event Action<string>? ErrorLogged;

    public DiagnosticErrorLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityDesktopPilot",
            "logs");
    }

    public string CurrentLogFilePath =>
        Path.Combine(_logDirectory, $"errors-{DateTime.Now:yyyy-MM-dd}.log");

    public string Log(string component, Exception ex, string? context = null)
    {
        var origin = ExtractOrigin(ex);
        var summary = $"[{component}] {ex.GetType().Name}: {ex.Message} @ {origin}";

        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"TIME_LOCAL : {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"TIME_UTC   : {DateTime.UtcNow:O}");
        sb.AppendLine($"COMPONENT  : {component}");
        if (!string.IsNullOrWhiteSpace(context))
            sb.AppendLine($"CONTEXT    : {context}");
        sb.AppendLine($"EXCEPTION  : {ex.GetType().FullName}");
        sb.AppendLine($"MESSAGE    : {ex.Message}");
        sb.AppendLine($"ORIGIN     : {origin}");
        sb.AppendLine("STACKTRACE :");
        sb.AppendLine(ex.ToString());
        sb.AppendLine();

        lock (_lock)
        {
            _errorCount++;
            _lastErrorSummary = summary;
            try
            {
                Directory.CreateDirectory(_logDirectory);
                File.AppendAllText(CurrentLogFilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Never throw from error logger itself.
            }
        }

        try { ErrorLogged?.Invoke(summary); } catch { }
        return summary;
    }

    public static string ExtractOrigin(Exception ex)
    {
        try
        {
            var st = new StackTrace(ex, fNeedFileInfo: true);
            foreach (var frame in st.GetFrames())
            {
                var method = frame.GetMethod();
                var file = frame.GetFileName();
                int line = frame.GetFileLineNumber();
                if (!string.IsNullOrWhiteSpace(file))
                {
                    var shortFile = Path.GetFileName(file);
                    var methodName = method is null ? "unknown" : $"{method.DeclaringType?.Name}.{method.Name}";
                    return $"{shortFile}:{line} ({methodName})";
                }
            }

            var first = st.GetFrame(0)?.GetMethod();
            if (first is not null)
                return $"{first.DeclaringType?.Name}.{first.Name}";
        }
        catch { }

        return "unknown";
    }
}
