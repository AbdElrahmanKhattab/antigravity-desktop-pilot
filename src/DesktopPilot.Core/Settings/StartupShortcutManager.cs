namespace DesktopPilot.Core.Settings;

public sealed record StartupShortcutResult(bool Success, string ShortcutPath, string? Error = null);

/// <summary>
/// Manages the optional per-user Windows Startup folder shortcut
/// (%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Antigravity Desktop Pilot.lnk).
/// Uses zero admin rights and zero Registry edits.
/// </summary>
public sealed class StartupShortcutManager
{
    public const string ShortcutFileName = "Antigravity Desktop Pilot.lnk";
    public const string ShortcutDescription = "Antigravity Desktop Pilot — Windows UIA-First AI Companion";

    public delegate void ShortcutWriter(string shortcutPath, string targetExePath, string workingDirectory, string? iconPath, string description);

    private readonly string _startupDirectory;
    private readonly ShortcutWriter _shortcutWriter;

    public StartupShortcutManager(string? startupDirectory = null, ShortcutWriter? shortcutWriter = null)
    {
        _startupDirectory = string.IsNullOrWhiteSpace(startupDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
            : startupDirectory;
        _shortcutWriter = shortcutWriter ?? CreateWindowsShortcutViaCom;
    }

    public string ShortcutPath => Path.Combine(_startupDirectory, ShortcutFileName);

    public bool IsEnabled() => File.Exists(ShortcutPath);

    public StartupShortcutResult SetEnabled(bool enabled, string? targetExePath = null, string? workingDirectory = null, string? iconPath = null)
    {
        return enabled
            ? Enable(targetExePath, workingDirectory, iconPath)
            : Disable();
    }

    public StartupShortcutResult Enable(string? targetExePath = null, string? workingDirectory = null, string? iconPath = null)
    {
        var shortcutPath = ShortcutPath;
        try
        {
            var resolvedExe = string.IsNullOrWhiteSpace(targetExePath)
                ? Environment.ProcessPath
                : targetExePath;

            if (string.IsNullOrWhiteSpace(resolvedExe) || !File.Exists(resolvedExe))
            {
                return new StartupShortcutResult(false, shortcutPath, "Target executable does not exist.");
            }

            var fullExe = Path.GetFullPath(resolvedExe);
            var workDir = !string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetFullPath(workingDirectory)
                : (Path.GetDirectoryName(fullExe) ?? AppContext.BaseDirectory);

            var resolvedIcon = iconPath;
            if (string.IsNullOrWhiteSpace(resolvedIcon))
            {
                var candidateIcon = Path.Combine(workDir, "assets", "antigravity-desktop-pilot.ico");
                if (File.Exists(candidateIcon))
                    resolvedIcon = candidateIcon;
            }

            Directory.CreateDirectory(_startupDirectory);
            _shortcutWriter(shortcutPath, fullExe, workDir, resolvedIcon, ShortcutDescription);
            return new StartupShortcutResult(true, shortcutPath);
        }
        catch (Exception ex)
        {
            return new StartupShortcutResult(false, shortcutPath, ex.Message);
        }
    }

    public StartupShortcutResult Disable()
    {
        var shortcutPath = ShortcutPath;
        try
        {
            if (File.Exists(shortcutPath))
                File.Delete(shortcutPath);
            return new StartupShortcutResult(true, shortcutPath);
        }
        catch (Exception ex)
        {
            return new StartupShortcutResult(false, shortcutPath, ex.Message);
        }
    }

    private static void CreateWindowsShortcutViaCom(
        string shortcutPath,
        string targetExePath,
        string workingDirectory,
        string? iconPath,
        string description)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Startup shortcuts are only supported on Windows.");

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM object is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetExePath;
        shortcut.WorkingDirectory = workingDirectory;
        shortcut.Description = description;
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
            shortcut.IconLocation = $"{iconPath},0";
        shortcut.Save();
    }
}
