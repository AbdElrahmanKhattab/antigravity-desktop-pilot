using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DesktopPilot.Core.Voice;

public sealed record ModelDownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double BytesPerSecond,
    double Percent,
    string Status,
    string Detail);

public sealed record ModelDownloadResult(
    bool Succeeded,
    string DestinationPath,
    bool SkippedAlreadyVerified,
    string? Error = null);

/// <summary>
/// Shared, dependency-free streaming model downloader with MB/speed progress,
/// Cancel/Retry, temporary .download staging, strict SHA-256 verification before atomic move,
/// and disk usage / delete helpers. Safe to compile into both DesktopPilot.Core and DesktopPilot.Installer.
/// </summary>
public sealed class ModelDownloadService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public ModelDownloadService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AntigravityDesktopPilot-ModelDownloader/1.2");
            _ownsHttpClient = true;
        }
    }

    public static bool VerifySha256(string path, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(expectedHex) || !File.Exists(path))
            return false;
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return string.Equals(Convert.ToHexStringLower(hash), expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    public async Task<ModelDownloadResult> DownloadAndVerifyAsync(
        ModelArtifactSpec artifact,
        string destinationPath,
        IProgress<ModelDownloadProgress>? progress = null,
        int maxRetries = 2,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artifact.DownloadUrl))
            throw new ArgumentException("Artifact DownloadUrl cannot be empty.", nameof(artifact));
        if (string.IsNullOrWhiteSpace(artifact.ExpectedSha256))
            throw new ArgumentException("Artifact ExpectedSha256 is mandatory for verified downloads.", nameof(artifact));
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path cannot be empty.", nameof(destinationPath));

        var fullDest = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        if (VerifySha256(fullDest, artifact.ExpectedSha256))
        {
            long existingSize = new FileInfo(fullDest).Length;
            progress?.Report(new ModelDownloadProgress(
                existingSize, existingSize, 0, 100,
                $"{artifact.FileName} verified.",
                "Already downloaded and SHA-256 verified."));
            return new ModelDownloadResult(true, fullDest, SkippedAlreadyVerified: true);
        }

        int attempts = Math.Max(1, maxRetries + 1);
        Exception? lastTransient = null;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var tempPath = $"{fullDest}.{Guid.NewGuid():N}.download";
            try
            {
                await DownloadSingleAttemptAsync(artifact, tempPath, progress, attempt, attempts, ct);

                progress?.Report(new ModelDownloadProgress(
                    artifact.SizeBytes, artifact.SizeBytes, 0, 99,
                    $"Verifying {artifact.FileName} SHA-256…",
                    "Checking cryptographic integrity before activating model"));

                if (!VerifySha256(tempPath, artifact.ExpectedSha256))
                {
                    var actual = ComputeSha256Hex(tempPath);
                    throw new InvalidDataException(
                        $"SHA-256 mismatch for {artifact.FileName}: expected {artifact.ExpectedSha256}, got {actual}.");
                }

                File.Move(tempPath, fullDest, overwrite: true);
                long finalSize = new FileInfo(fullDest).Length;
                progress?.Report(new ModelDownloadProgress(
                    finalSize, finalSize, 0, 100,
                    $"{artifact.FileName} ready.",
                    "SHA-256 verified."));
                return new ModelDownloadResult(true, fullDest, SkippedAlreadyVerified: false);
            }
            catch (OperationCanceledException)
            {
                SafeDeleteFile(tempPath);
                throw;
            }
            catch (InvalidDataException)
            {
                SafeDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex) when (attempt < attempts && ex is HttpRequestException or IOException or TaskCanceledException)
            {
                SafeDeleteFile(tempPath);
                lastTransient = ex;
                progress?.Report(new ModelDownloadProgress(
                    0, artifact.SizeBytes, 0, 0,
                    $"Retrying {artifact.FileName} ({attempt}/{attempts})…",
                    ex.Message));
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
            }
            catch
            {
                SafeDeleteFile(tempPath);
                throw;
            }
        }

        throw lastTransient ?? new IOException($"Failed to download {artifact.FileName}.");
    }

    private async Task DownloadSingleAttemptAsync(
        ModelArtifactSpec artifact,
        string tempPath,
        IProgress<ModelDownloadProgress>? progress,
        int attempt,
        int maxAttempts,
        CancellationToken ct)
    {
        using var resp = await _http.GetAsync(artifact.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? artifact.SizeBytes;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(tempPath);

        var buffer = new byte[81920];
        long readTotal = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = -500;
        string statusPrefix = maxAttempts > 1 && attempt > 1
            ? $"Downloading {artifact.FileName} (attempt {attempt}/{maxAttempts})…"
            : $"Downloading {artifact.FileName}…";

        while (true)
        {
            int n = await src.ReadAsync(buffer, ct);
            if (n == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            readTotal += n;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (elapsedMs - lastReportMs >= 140 || (totalBytes > 0 && readTotal >= totalBytes))
            {
                lastReportMs = elapsedMs;
                double elapsedSec = Math.Max(0.05, elapsedMs / 1000.0);
                double bps = readTotal / elapsedSec;
                double pct = totalBytes > 0 ? Math.Clamp((double)readTotal / totalBytes * 98.0, 0, 98.0) : 50.0;
                string speedText = $"{bps / 1_048_576.0:0.1} MB/s";
                string detail = totalBytes > 0
                    ? $"{readTotal / 1_048_576.0:0.1} MB / {totalBytes / 1_048_576.0:0.1} MB · {speedText}"
                    : $"{readTotal / 1_048_576.0:0.1} MB · {speedText}";
                progress?.Report(new ModelDownloadProgress(readTotal, totalBytes, bps, pct, statusPrefix, detail));
            }
        }
    }

    public static async Task ExtractTarBz2Async(string archivePath, string destinationDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("Archive not found for extraction.", archivePath);

        Directory.CreateDirectory(destinationDir);
        var psi = new ProcessStartInfo
        {
            FileName = "tar.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-xjf");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(destinationDir);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch Windows tar.exe to extract archive.");
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var err = await errTask;
        if (proc.ExitCode != 0)
            throw new IOException($"tar.exe failed extracting {Path.GetFileName(archivePath)} (exit {proc.ExitCode}): {err.Trim()}");
    }

    public static long DeleteModelFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return 0;
        long bytes = new FileInfo(filePath).Length;
        File.Delete(filePath);
        return bytes;
    }

    public static long DeleteModelDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return 0;
        long bytes = GetDirectorySizeBytes(dirPath);
        Directory.Delete(dirPath, recursive: true);
        return bytes;
    }

    public static long GetInstalledModelsDiskUsageBytes(string? modelsRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot;
        return GetDirectorySizeBytes(root);
    }

    private static long GetDirectorySizeBytes(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".download", StringComparison.OrdinalIgnoreCase)) continue;
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static void SafeDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
