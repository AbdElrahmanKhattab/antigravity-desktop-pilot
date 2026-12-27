using System.Diagnostics;

namespace DesktopPilot.Core.Memory;

public interface IAppVersionDetector
{
    string? TryGetVersionByPid(int pid);
    string? TryGetVersionByProcessName(string processName);
}

public sealed class WindowsAppVersionDetector : IAppVersionDetector
{
    public string? TryGetVersionByPid(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            var fvi = proc.MainModule?.FileVersionInfo;
            return NormalizeVersion(fvi?.ProductVersion) ?? NormalizeVersion(fvi?.FileVersion);
        }
        catch
        {
            return null;
        }
    }

    public string? TryGetVersionByProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var clean = Path.GetFileNameWithoutExtension(processName.Trim());
        if (string.IsNullOrWhiteSpace(clean)) return null;
        try
        {
            var procs = Process.GetProcessesByName(clean);
            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        var fvi = p.MainModule?.FileVersionInfo;
                        var ver = NormalizeVersion(fvi?.ProductVersion) ?? NormalizeVersion(fvi?.FileVersion);
                        if (!string.IsNullOrWhiteSpace(ver)) return ver;
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        catch { }
        return null;
    }

    public static string? NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        int plus = trimmed.IndexOf('+');
        if (plus > 0) trimmed = trimmed[..plus];
        int space = trimmed.IndexOf(' ');
        if (space > 0) trimmed = trimmed[..space];
        trimmed = trimmed.TrimEnd('.', '-', '_');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}
