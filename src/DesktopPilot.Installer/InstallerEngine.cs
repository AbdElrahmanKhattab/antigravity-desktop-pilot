using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopPilot.Installer;

public sealed record InstallOptions(
    string InstallDirectory,
    bool DownloadWhisperVoice,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcut,
    bool LaunchAfterInstall,
    bool EnableAutoUpdateCheck = true,
    bool StartWithWindows = false);

public sealed record InstallProgress(double Percent, string Status, string Detail);

public static class InstallerEngine
{
    public const string AntigravityDownloadUrl = "https://antigravity.google";
    public const string PayloadResourceName = "DesktopPilot.Payload.zip";

    public const string NexusUrl = "https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip";
    public const string NexusZipSha256 = "5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf";
    public const string NexusExeSha256 = "9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715";

    public const string WhisperUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin";
    public const string WhisperSha256 = "AE85E4A935D7A567BD102FE55AFC16BB595BDB618E11B2FC7591BC08120411BB";

    public const string StartupShortcutFileName = "Antigravity Desktop Pilot.lnk";

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "AntigravityDesktopPilot");

    public static string DefaultSettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AntigravityDesktopPilot",
        "settings.json");

    public static string GetStartupShortcutPath(string? startupDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(startupDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
            : startupDir;
        return Path.Combine(dir, StartupShortcutFileName);
    }

    public static bool IsStartupShortcutPresent(string? startupDir = null) =>
        File.Exists(GetStartupShortcutPath(startupDir));

    public static bool ReadExistingAutoUpdatePreference(string? settingsPath = null, bool defaultValue = true)
    {
        var path = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsFilePath : settingsPath;
        try
        {
            if (!File.Exists(path)) return defaultValue;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is not null &&
                node.TryGetPropertyValue("EnableAutoUpdateCheck", out var prop) &&
                prop is JsonValue jv &&
                jv.TryGetValue<bool>(out var existing))
            {
                return existing;
            }
        }
        catch { }
        return defaultValue;
    }

    public static void MergeAutoUpdatePreference(bool enabled, string? settingsPath = null)
    {
        var path = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsFilePath : settingsPath;
        JsonObject root;
        try
        {
            if (File.Exists(path))
            {
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }
        }
        catch
        {
            root = new JsonObject();
        }

        root["EnableAutoUpdateCheck"] = enabled;

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var opts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(tempPath, root.ToJsonString(opts));
        File.Move(tempPath, path, overwrite: true);
    }

    public static bool ApplyStartupShortcut(
        bool enabled,
        string appExe,
        string installDir,
        string iconPath,
        string? startupDir = null)
    {
        var startupLnk = GetStartupShortcutPath(startupDir);
        try
        {
            if (enabled)
            {
                if (!File.Exists(appExe))
                    return false;
                var dir = Path.GetDirectoryName(startupLnk);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                CreateShortcut(
                    startupLnk,
                    appExe,
                    installDir,
                    iconPath,
                    "Antigravity Desktop Pilot — Windows UIA-First AI Companion");
                return true;
            }

            if (File.Exists(startupLnk))
                File.Delete(startupLnk);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool HasEmbeddedPayload(out long bytes)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(PayloadResourceName);
        if (stream is null)
        {
            bytes = 0;
            return false;
        }
        bytes = stream.Length;
        return true;
    }

    public static string? FindAgyPath()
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
        return null;
    }

    public static async Task RunInstallAsync(InstallOptions options, IProgress<InstallProgress> progress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.InstallDirectory))
            throw new InvalidOperationException("Install directory cannot be empty.");

        var installDir = Path.GetFullPath(options.InstallDirectory.Trim());
        progress.Report(new InstallProgress(3, "Preparing installation folder…", installDir));

        StopRunningPilotProcesses();
        Directory.CreateDirectory(installDir);

        // 1. Extract embedded self-contained payload (5% -> 45%)
        await ExtractEmbeddedPayloadAsync(installDir, progress, ct);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AntigravityDesktopPilot-Setup/1.0");

        // 2. Download & SHA-256 verify NexusWindows v3.20.14 (45% -> 65%)
        await EnsureNexusWindowsAsync(http, installDir, progress, ct);

        // 3. Optionally download & SHA-256 verify local Whisper voice model (65% -> 92%)
        if (options.DownloadWhisperVoice)
        {
            await EnsureWhisperModelAsync(http, installDir, progress, ct);
        }
        else
        {
            progress.Report(new InstallProgress(92, "Skipped optional offline voice model.", "You can re-run Setup anytime to add local voice."));
        }

        // 4. Create Desktop & Start Menu shortcuts (92% -> 100%)
        progress.Report(new InstallProgress(95, "Creating shortcuts…", "Wiring custom Antigravity Desktop Pilot icon"));
        var appExe = Path.Combine(installDir, "DesktopPilot.App.exe");
        var iconPath = Path.Combine(installDir, "assets", "antigravity-desktop-pilot.ico");
        var uninstallCmd = Path.Combine(installDir, "Uninstall-DesktopPilot.cmd");

        if (options.CreateDesktopShortcut)
        {
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Antigravity Desktop Pilot.lnk");
            CreateShortcut(desktopLnk, appExe, installDir, iconPath, "Antigravity Desktop Pilot — Windows UIA-First AI Companion");
        }

        if (options.CreateStartMenuShortcut)
        {
            var startFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Antigravity Desktop Pilot");
            Directory.CreateDirectory(startFolder);
            CreateShortcut(
                Path.Combine(startFolder, "Antigravity Desktop Pilot.lnk"),
                appExe, installDir, iconPath,
                "Antigravity Desktop Pilot — Windows UIA-First AI Companion");
            if (File.Exists(uninstallCmd))
            {
                CreateShortcut(
                    Path.Combine(startFolder, "Uninstall Antigravity Desktop Pilot.lnk"),
                    uninstallCmd, installDir, iconPath,
                    "Uninstall Antigravity Desktop Pilot");
            }
        }

        // 5. Persist auto-update preference (merging with any existing settings) and apply optional Startup shortcut
        progress.Report(new InstallProgress(98, "Applying preferences & startup options…", "Preserving existing user settings"));
        MergeAutoUpdatePreference(options.EnableAutoUpdateCheck);
        ApplyStartupShortcut(options.StartWithWindows, appExe, installDir, iconPath);

        progress.Report(new InstallProgress(100, "Installation complete!", $"Installed to {installDir}"));
    }

    private static void StopRunningPilotProcesses()
    {
        foreach (var name in new[] { "DesktopPilot.App", "DesktopPilot.Bridge" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }
    }

    private static async Task ExtractEmbeddedPayloadAsync(string installDir, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var asm = Assembly.GetExecutingAssembly();
        await using var resStream = asm.GetManifestResourceStream(PayloadResourceName)
            ?? throw new InvalidOperationException("Embedded application payload was not found inside this setup executable.");

        using var archive = new ZipArchive(resStream, ZipArchiveMode.Read, leaveOpen: true);
        var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        int total = Math.Max(1, entries.Count);

        for (int i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            var destPath = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
            if (!destPath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsafe archive entry path: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using var entryStream = entry.Open();
            await using var outStream = File.Create(destPath);
            await entryStream.CopyToAsync(outStream, ct);

            if (i % 8 == 0 || i == entries.Count - 1)
            {
                double pct = 5.0 + (40.0 * (i + 1) / total);
                progress.Report(new InstallProgress(pct, "Installing application files…", $"{i + 1} / {total} files ({entry.Name})"));
            }
        }
    }

    private static async Task EnsureNexusWindowsAsync(HttpClient http, string installDir, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var nexusDir = Path.Combine(installDir, "vendor", "nexus-windows");
        var nexusExe = Path.Combine(nexusDir, "NexusWindows.exe");
        Directory.CreateDirectory(nexusDir);

        if (VerifySha256(nexusExe, NexusExeSha256))
        {
            progress.Report(new InstallProgress(65, "NexusWindows v3.20.14 verified.", "Already up to date."));
            return;
        }

        var tempZip = Path.Combine(Path.GetTempPath(), $"NexusWindows-v3.20.14-{Guid.NewGuid():N}.zip");
        var tempExtract = Path.Combine(Path.GetTempPath(), $"NexusWindows-extract-{Guid.NewGuid():N}");
        try
        {
            await DownloadFileWithProgressAsync(http, NexusUrl, tempZip, 45, 60, "Downloading NexusWindows v3.20.14 (~13 MB)…", progress, ct);
            progress.Report(new InstallProgress(61, "Verifying NexusWindows SHA-256…", "Checking archive integrity"));
            if (!VerifySha256(tempZip, NexusZipSha256))
                throw new InvalidOperationException("SHA-256 verification failed for NexusWindows-win-x64.zip.");

            ZipFile.ExtractToDirectory(tempZip, tempExtract, overwriteFiles: true);
            var engineExe = Path.Combine(tempExtract, "engine", "NexusWindows.exe");
            var engineGuards = Path.Combine(tempExtract, "engine", "garde-fous.json");
            if (!File.Exists(engineExe))
                throw new InvalidOperationException("Expected engine\\NexusWindows.exe inside NexusWindows archive.");

            File.Copy(engineExe, nexusExe, overwrite: true);
            if (File.Exists(engineGuards))
                File.Copy(engineGuards, Path.Combine(nexusDir, "garde-fous.json"), overwrite: true);

            if (!VerifySha256(nexusExe, NexusExeSha256))
                throw new InvalidOperationException("SHA-256 verification failed for extracted NexusWindows.exe.");

            progress.Report(new InstallProgress(65, "NexusWindows v3.20.14 verified.", "SHA-256 checksum matched."));
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, true); } catch { }
        }
    }

    private static async Task EnsureWhisperModelAsync(HttpClient http, string installDir, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        var whisperDir = Path.Combine(installDir, "vendor", "whisper-models");
        var whisperFile = Path.Combine(whisperDir, "ggml-small-q5_1.bin");
        Directory.CreateDirectory(whisperDir);

        if (VerifySha256(whisperFile, WhisperSha256))
        {
            progress.Report(new InstallProgress(92, "Whisper voice model verified.", "Already up to date."));
            return;
        }

        var tempFile = Path.Combine(whisperDir, $"ggml-small-q5_1.bin.tmp.{Guid.NewGuid():N}");
        try
        {
            await DownloadFileWithProgressAsync(http, WhisperUrl, tempFile, 65, 90, "Downloading offline Whisper voice model (~181 MB)…", progress, ct);
            progress.Report(new InstallProgress(91, "Verifying Whisper model SHA-256…", "Checking model integrity"));
            if (!VerifySha256(tempFile, WhisperSha256))
                throw new InvalidOperationException("SHA-256 verification failed for ggml-small-q5_1.bin.");

            File.Move(tempFile, whisperFile, overwrite: true);
            progress.Report(new InstallProgress(92, "Whisper voice model verified.", "Offline Arabic + English voice ready."));
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static async Task DownloadFileWithProgressAsync(
        HttpClient http, string url, string destination, double startPct, double endPct,
        string statusTitle, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long totalBytes = resp.Content.Headers.ContentLength ?? -1;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(destination);
        var buffer = new byte[81920];
        long readTotal = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = -500;

        while (true)
        {
            int n = await src.ReadAsync(buffer, ct);
            if (n == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            readTotal += n;

            if (sw.ElapsedMilliseconds - lastReportMs >= 140 || (totalBytes > 0 && readTotal == totalBytes))
            {
                lastReportMs = sw.ElapsedMilliseconds;
                double frac = totalBytes > 0 ? Math.Clamp((double)readTotal / totalBytes, 0, 1) : 0.5;
                double pct = startPct + ((endPct - startPct) * frac);
                string detail = totalBytes > 0
                    ? $"{readTotal / 1048576.0:0.1} MB / {totalBytes / 1048576.0:0.1} MB ({frac * 100:0}%)"
                    : $"{readTotal / 1048576.0:0.1} MB downloaded…";
                progress.Report(new InstallProgress(pct, statusTitle, detail));
            }
        }
    }

    public static bool VerifySha256(string path, string expectedHex)
    {
        if (!File.Exists(path)) return false;
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return string.Equals(Convert.ToHexStringLower(hash), expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM object is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.Description = description;
        if (File.Exists(iconPath))
            shortcut.IconLocation = $"{iconPath},0";
        shortcut.Save();
    }
}
