using System.Net.Http.Headers;
using System.Text.Json;

namespace DesktopPilot.Core.Updates;

public interface IUpdateCheckService
{
    Task<UpdateCheckResult> CheckForUpdateAsync(
        bool enabled,
        SemVer currentVersion,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only, unauthenticated GitHub Releases update checker.
/// Sends zero user/session identifiers, never downloads binaries, and degrades silently on any network/API error.
/// </summary>
public sealed class GitHubReleaseUpdateCheckService : IUpdateCheckService, IDisposable
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest";
    public const string AllowedReleasePathPrefix = "/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _timeout;

    public GitHubReleaseUpdateCheckService(
        HttpClient? httpClient = null,
        TimeSpan? timeout = null)
    {
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan // Per-request timeout is enforced via linked CTS.
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        bool enabled,
        SemVer currentVersion,
        CancellationToken cancellationToken = default)
    {
        if (!enabled)
            return new UpdateCheckResult(UpdateCheckStatus.Disabled, currentVersion);

        if (cancellationToken.IsCancellationRequested)
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "cancelled");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AntigravityDesktopPilot", currentVersion.ToString()));
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    currentVersion,
                    ErrorReason: $"http_{statusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return ParseReleaseResponse(json, currentVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "cancelled");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "timeout");
        }
        catch (HttpRequestException ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: $"network_error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: $"unexpected_error: {ex.Message}");
        }
    }

    public static UpdateCheckResult ParseReleaseResponse(string? json, SemVer currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "empty_response");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "invalid_json_root");

            if (!TryGetStringProperty(root, "tag_name", out var tagName) || string.IsNullOrWhiteSpace(tagName))
                return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "missing_tag_name");

            if (!SemVer.TryParse(tagName, out var latestVersion))
                return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "invalid_tag_version");

            if (!TryGetStringProperty(root, "html_url", out var htmlUrl) || !IsAllowedReleaseUrl(htmlUrl))
                return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "invalid_release_url");

            TryGetStringProperty(root, "name", out var releaseName);

            var status = latestVersion > currentVersion
                ? UpdateCheckStatus.UpdateAvailable
                : UpdateCheckStatus.UpToDate;

            return new UpdateCheckResult(
                status,
                currentVersion,
                LatestVersion: latestVersion,
                ReleaseTag: tagName.Trim(),
                ReleaseName: string.IsNullOrWhiteSpace(releaseName) ? null : releaseName.Trim(),
                ReleaseUrl: htmlUrl!.Trim());
        }
        catch (JsonException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentVersion, ErrorReason: "malformed_json");
        }
    }

    public static bool IsAllowedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (!uri.AbsolutePath.StartsWith(AllowedReleasePathPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        // Require something after "/releases/" (e.g., "tag/v1.3.0") and reject traversal segments.
        if (uri.AbsolutePath.Length <= AllowedReleasePathPrefix.Length)
            return false;

        if (uri.AbsolutePath.Contains("..", StringComparison.Ordinal))
            return false;

        return true;
    }

    private static bool TryGetStringProperty(JsonElement obj, string propertyName, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;

        value = prop.GetString();
        return true;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
