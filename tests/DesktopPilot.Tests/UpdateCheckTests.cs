using System.Net;
using System.Text;
using DesktopPilot.Core.Updates;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class UpdateCheckTests
{
    private const string ValidReleaseUrl = "https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0";

    [Theory]
    [InlineData("1.0.0", "v1.1.0", -1)]
    [InlineData("1.1.0", "v1.1.0", 0)]
    [InlineData("1.2.0", "v1.1.0", 1)]
    [InlineData("1.9.0", "v1.10.0", -1)]
    [InlineData("1.2.9", "v1.2.10", -1)]
    [InlineData("1.0.0", "v2.0.0", -1)]
    [InlineData("1.2.0-alpha.1", "1.2.0-alpha.2", -1)]
    [InlineData("1.2.0-alpha.2", "1.2.0-beta.1", -1)]
    [InlineData("1.2.0-beta.1", "1.2.0-rc.1", -1)]
    [InlineData("1.2.0-rc.1", "1.2.0", -1)]
    [InlineData("1.2.0-1", "1.2.0-alpha", -1)]
    [InlineData("V1.2.0+abc123", "1.2.0", 0)]
    public void SemVer_ComparesCorrectly(string leftRaw, string rightRaw, int expectedSign)
    {
        Assert.True(SemVer.TryParse(leftRaw, out var left));
        Assert.True(SemVer.TryParse(rightRaw, out var right));
        Assert.Equal(expectedSign, Math.Sign(left.CompareTo(right)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-alpha..1")]
    public void SemVer_RejectsInvalidStrings(string raw)
    {
        Assert.False(SemVer.TryParse(raw, out _));
    }

    [Fact]
    public void SemVer_FromAssemblyVersion_NormalizesFourPartVersion()
    {
        var semver = SemVer.FromVersion(new Version(1, 2, 3, 456));
        Assert.Equal(new SemVer(1, 2, 3), semver);
    }

    [Theory]
    [InlineData("https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0", true)]
    [InlineData("https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/latest", true)]
    [InlineData("http://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0", false)]
    [InlineData("https://evil.example.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0", false)]
    [InlineData("https://github.com/other/repo/releases/tag/v1.3.0", false)]
    [InlineData("https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/", false)]
    [InlineData("https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/../issues/1", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    public void IsAllowedReleaseUrl_ValidatesStrictly(string url, bool expected)
    {
        Assert.Equal(expected, GitHubReleaseUpdateCheckService.IsAllowedReleaseUrl(url));
    }

    [Fact]
    public void ParseReleaseResponse_ValidNewerRelease_ReturnsUpdateAvailable()
    {
        var json = """
        {
          "tag_name": "v1.3.0",
          "name": "v1.3.0 — Auto-Update",
          "html_url": "https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0"
        }
        """;

        var result = GitHubReleaseUpdateCheckService.ParseReleaseResponse(json, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(new SemVer(1, 3, 0), result.LatestVersion);
        Assert.Equal("v1.3.0", result.ReleaseTag);
        Assert.Equal(ValidReleaseUrl, result.ReleaseUrl);
    }

    [Theory]
    [InlineData("""{"html_url":"https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0"}""", "missing_tag_name")]
    [InlineData("""{"tag_name":"v1.3.0"}""", "invalid_release_url")]
    [InlineData("""{"tag_name":"v1.3.0","html_url":"https://evil.example/releases/tag/v1.3.0"}""", "invalid_release_url")]
    [InlineData("""{"tag_name":"not-a-version","html_url":"https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0"}""", "invalid_tag_version")]
    [InlineData("""not-json""", "malformed_json")]
    [InlineData("""[1,2,3]""", "invalid_json_root")]
    public void ParseReleaseResponse_InvalidPayloads_FailGracefully(string json, string expectedError)
    {
        var result = GitHubReleaseUpdateCheckService.ParseReleaseResponse(json, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(expectedError, result.ErrorReason);
    }

    [Fact]
    public async Task CheckForUpdateAsync_WhenDisabled_MakesNoHttpRequest()
    {
        int requestCount = 0;
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            requestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: false, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.Disabled, result.Status);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task CheckForUpdateAsync_SendsMinimalReadOnlyHeadersAndDetectsNewerVersion()
    {
        HttpRequestMessage? captured = null;
        var payload = """{"tag_name":"v1.3.0","html_url":"https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.3.0"}""";
        using var http = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal(GitHubReleaseUpdateCheckService.LatestReleaseApiUrl, captured.RequestUri!.ToString());
        Assert.Null(captured.Headers.Authorization);
        Assert.Contains(captured.Headers.UserAgent, ua => ua.Product?.Name == "AntigravityDesktopPilot");
        Assert.Contains(captured.Headers.Accept, a => a.MediaType == "application/vnd.github+json");
    }

    [Fact]
    public async Task CheckForUpdateAsync_EqualVersion_ReturnsUpToDate()
    {
        var payload = """{"tag_name":"v1.2.0","html_url":"https://github.com/AbdElrahmanKhattab/antigravity-desktop-pilot/releases/tag/v1.2.0"}""";
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            })));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "http_403")]
    [InlineData(HttpStatusCode.TooManyRequests, "http_429")]
    [InlineData(HttpStatusCode.NotFound, "http_404")]
    [InlineData(HttpStatusCode.InternalServerError, "http_500")]
    public async Task CheckForUpdateAsync_HttpErrors_FailGracefully(HttpStatusCode statusCode, string expectedReason)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode))));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(expectedReason, result.ErrorReason);
    }

    [Fact]
    public async Task CheckForUpdateAsync_OfflineNetworkException_FailsGracefully()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("No such host is known.")));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.StartsWith("network_error:", result.ErrorReason);
    }

    [Fact]
    public async Task CheckForUpdateAsync_Timeout_FailsGracefully()
    {
        using var http = new HttpClient(new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var svc = new GitHubReleaseUpdateCheckService(http, timeout: TimeSpan.FromMilliseconds(50));

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal("timeout", result.ErrorReason);
    }

    [Fact]
    public async Task CheckForUpdateAsync_Cancellation_FailsGracefully()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        using var svc = new GitHubReleaseUpdateCheckService(http);

        var result = await svc.CheckForUpdateAsync(enabled: true, new SemVer(1, 2, 0), cts.Token);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal("cancelled", result.ErrorReason);
    }

    [Fact]
    public void UpdateNotificationPolicy_SuppressesDuringSensitiveSession()
    {
        var result = new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable,
            new SemVer(1, 2, 0),
            new SemVer(1, 3, 0),
            ReleaseTag: "v1.3.0",
            ReleaseUrl: ValidReleaseUrl);

        var suppressed = UpdateNotificationPolicy.Evaluate(result, isSensitiveSessionActive: true);
        Assert.False(suppressed.ShouldNotify);

        var allowed = UpdateNotificationPolicy.Evaluate(result, isSensitiveSessionActive: false);
        Assert.True(allowed.ShouldNotify);
        Assert.Equal(ValidReleaseUrl, allowed.ReleaseUrl);

        var deduped = UpdateNotificationPolicy.Evaluate(result, isSensitiveSessionActive: false, alreadyNotifiedTag: "v1.3.0");
        Assert.False(deduped.ShouldNotify);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
