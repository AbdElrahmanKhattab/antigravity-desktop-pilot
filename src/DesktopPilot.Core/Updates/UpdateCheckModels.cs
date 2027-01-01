namespace DesktopPilot.Core.Updates;

public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    Disabled,
    Failed
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    SemVer CurrentVersion,
    SemVer? LatestVersion = null,
    string? ReleaseTag = null,
    string? ReleaseName = null,
    string? ReleaseUrl = null,
    string? ErrorReason = null);

public sealed record UpdateNotificationDecision(
    bool ShouldNotify,
    string? Title = null,
    string? Message = null,
    string? ReleaseUrl = null,
    string? ReleaseTag = null);

/// <summary>
/// Protocol-level notification gate for update results:
/// enforces Sensitive Session suppression, validated release URLs, and once-per-session deduplication.
/// </summary>
public static class UpdateNotificationPolicy
{
    public static UpdateNotificationDecision Evaluate(
        UpdateCheckResult result,
        bool isSensitiveSessionActive,
        string? alreadyNotifiedTag = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (isSensitiveSessionActive)
            return new UpdateNotificationDecision(false);

        if (result.Status != UpdateCheckStatus.UpdateAvailable)
            return new UpdateNotificationDecision(false);

        if (result.LatestVersion is null ||
            string.IsNullOrWhiteSpace(result.ReleaseTag) ||
            !GitHubReleaseUpdateCheckService.IsAllowedReleaseUrl(result.ReleaseUrl))
        {
            return new UpdateNotificationDecision(false);
        }

        if (!string.IsNullOrWhiteSpace(alreadyNotifiedTag) &&
            string.Equals(alreadyNotifiedTag, result.ReleaseTag, StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateNotificationDecision(false);
        }

        var tag = result.ReleaseTag.Trim();
        var title = $"Desktop Pilot {tag} Available";
        var message = $"A newer version ({tag}) is available on GitHub Releases (current: v{result.CurrentVersion}).";
        return new UpdateNotificationDecision(true, title, message, result.ReleaseUrl, tag);
    }
}
