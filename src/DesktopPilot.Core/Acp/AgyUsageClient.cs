using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace DesktopPilot.Core.Acp;

public sealed record QuotaBucket(
    string Id,
    string Name,
    string Window,
    double RemainingFraction,
    string? ResetTime,
    string? Description);

public sealed record QuotaGroup(
    string Name,
    string? Description,
    IReadOnlyList<QuotaBucket> Buckets);

public sealed record AccountUsageSnapshot(
    DateTime FetchedAtUtc,
    IReadOnlyList<QuotaGroup> Groups,
    string? Error = null);

public static class AgyUsageClient
{
    public static async Task<AccountUsageSnapshot> FetchAsync(
        string? agyPath = null,
        CancellationToken ct = default,
        int timeoutSeconds = 12)
    {
        agyPath ??= AcpSessionClient.ResolveDefaultAgyPath();
        if (!File.Exists(agyPath))
        {
            return new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), $"agy.exe not found at '{agyPath}'.");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = agyPath,
                Arguments = "usage --json",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), "Failed to start agy.exe usage.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 2, 20)));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await outTask;
            var stderr = await errTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                var errMsg = string.IsNullOrWhiteSpace(stderr) ? $"Exit code {proc.ExitCode}" : stderr.Trim();
                return new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), errMsg);
            }

            return ParseUsageJson(stdout);
        }
        catch (Exception ex)
        {
            return new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), ex.Message);
        }
    }

    public static AccountUsageSnapshot ParseUsageJson(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        var groupsNode = root?["command"]?["data"]?["groups"] as JsonArray;
        if (groupsNode is null)
        {
            return new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), "Unexpected usage JSON format.");
        }

        var groups = new List<QuotaGroup>();
        foreach (var g in groupsNode)
        {
            if (g is not JsonObject gObj) continue;
            var gName = gObj["name"]?.GetValue<string?>() ?? "Unknown";
            var gDesc = gObj["description"]?.GetValue<string?>();
            var buckets = new List<QuotaBucket>();

            if (gObj["buckets"] is JsonArray bArr)
            {
                foreach (var b in bArr)
                {
                    if (b is not JsonObject bObj) continue;
                    buckets.Add(new QuotaBucket(
                        bObj["id"]?.GetValue<string?>() ?? "",
                        bObj["name"]?.GetValue<string?>() ?? "",
                        bObj["window"]?.GetValue<string?>() ?? "",
                        bObj["remaining_fraction"]?.GetValue<double?>() ?? 0.0,
                        bObj["reset_time"]?.GetValue<string?>(),
                        bObj["description"]?.GetValue<string?>()));
                }
            }

            groups.Add(new QuotaGroup(gName, gDesc, buckets));
        }

        return new AccountUsageSnapshot(DateTime.UtcNow, groups);
    }
}
