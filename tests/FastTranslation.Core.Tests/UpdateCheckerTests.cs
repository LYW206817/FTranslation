using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Core.Tests;

public class UpdateCheckerTests : IDisposable
{
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private string PublisherKey => Convert.ToBase64String(_signer.ExportSubjectPublicKeyInfo());

    public void Dispose() => _signer.Dispose();

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string SourceA = "https://a.test/version.json";
    private const string SourceB = "https://b.test/version.json";

    private static readonly ReleaseVersion Current = ReleaseVersion.Parse("1.1.2");

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Reply> _routes;

        public StubHandler(params (string Url, HttpStatusCode Status, string Body, int DelayMs)[] routes)
        {
            _routes = routes.ToDictionary(
                route => route.Url,
                route => new Reply(route.Status, route.Body, route.DelayMs),
                StringComparer.Ordinal);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (!_routes.TryGetValue(url, out var reply))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (reply.DelayMs > 0)
            {
                await Task.Delay(reply.DelayMs, cancellationToken);
            }

            return new HttpResponseMessage(reply.Status)
            {
                Content = new StringContent(reply.Body),
            };
        }

        private readonly record struct Reply(HttpStatusCode Status, string Body, int DelayMs);
    }

    private static string Json(string version, string url, string sha, long size, string signature = "") =>
        JsonSerializer.Serialize(new { schema = UpdateManifest.Schema, payload = new { version, url, sha256 = sha, size, notes = "stub" }, signature });

    private string ValidJson(string version)
    {
        var manifest = new UpdateManifest(ReleaseVersion.Parse(version),
            "https://example.com/FastTranslation-Setup.exe", Sha, 53070995, "stub");
        var signature = _signer.SignData(manifest.GetSigningPayload(), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Json(version, manifest.DownloadUrl, Sha, manifest.SizeBytes, Convert.ToBase64String(signature));
    }

    private async Task<UpdateCheckResult> RunAsync(
        StubHandler handler, string[] urls, ReleaseVersion current)
    {
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var checker = new UpdateChecker(http, urls, current, PublisherKey);
        return await checker.CheckAsync(CancellationToken.None);
    }

    [Fact]
    public void Channel_prefers_the_self_hosted_manifest_and_keeps_pages_as_fallback()
    {
        Assert.Equal(
            new[]
            {
                "https://ftranslation.cn/updates/v2/version.json",
                "https://lyw206817.github.io/FTranslation-Updates/v2/version.json",
            },
            UpdateChannel.ManifestUrls);
    }

    [Fact]
    public async Task Check_SucceedsOnSecondSource_AndReportsWhichOneAnswered()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.InternalServerError, string.Empty, 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.2.0"), 0));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(SourceB, result.SourceUrl);
        Assert.Equal(ReleaseVersion.Parse("1.2.0"), result.Manifest!.Version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a public key")]
    public async Task Check_RejectsMissingOrInvalidAnchor(string? key)
    {
        using var http = new HttpClient(new StubHandler((SourceA, HttpStatusCode.OK, ValidJson("1.3.0"), 0)));
        var checker = new UpdateChecker(http, new[] { SourceA }, Current, key);
        var result = await checker.CheckAsync(CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("publisher key missing or invalid", result.Detail);
        Assert.Null(result.Manifest);
    }

    [Fact]
    public async Task Check_TamperedFastSourceCannotMaskValidSlowerSource()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, ValidJson("1.3.0").Replace("stub", "tampered"), 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.2.0"), 20));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(SourceB, result.SourceUrl);
    }

    [Fact]
    public async Task Check_AllSourcesFailSignatureValidation()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, Json("1.3.0", "https://example.com/x.exe", Sha, 42), 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.3.0").Replace("stub", "tampered"), 0));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains(SourceA + " -> publisher signature rejected", result.Detail);
        Assert.Contains(SourceB + " -> publisher signature rejected", result.Detail);
    }

    [Fact]
    public async Task Check_ReportsEverySourceWhenAllFail()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.InternalServerError, string.Empty, 0),
            (SourceB, HttpStatusCode.OK, "not json", 0));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Null(result.SourceUrl);
        Assert.Contains(SourceA, result.Detail);
        Assert.Contains("HTTP 500", result.Detail);
        Assert.Contains(SourceB, result.Detail);
        Assert.Contains("manifest is not valid JSON", result.Detail);
    }

    [Fact]
    public async Task Check_PrefersNewerSource_WhenAStaleSourceAnswersFirst()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, ValidJson("1.1.0"), 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.1.2"), 300));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, ReleaseVersion.Parse("1.1.0"));

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(ReleaseVersion.Parse("1.1.2"), result.Manifest!.Version);
        Assert.Equal(SourceB, result.SourceUrl);
    }

    [Fact]
    public async Task Check_WaitsForTheSlowerSourceBeforeSayingUpToDate()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, ValidJson("1.1.0"), 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.1.2"), 300));

        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(ReleaseVersion.Parse("1.1.2"), result.Manifest!.Version);
        Assert.Equal(SourceB, result.SourceUrl);
    }

    [Fact]
    public async Task Check_ReturnsFirstNewerVersion_WithoutWaitingForSlowSources()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, ValidJson("1.3.0"), 0),
            (SourceB, HttpStatusCode.OK, ValidJson("1.3.0"), 5000));

        var started = Stopwatch.StartNew();
        var result = await RunAsync(handler, new[] { SourceA, SourceB }, Current);
        started.Stop();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(SourceA, result.SourceUrl);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), "took " + started.Elapsed.TotalSeconds + "s");
    }

    [Theory]
    [InlineData("0123456789abcdef", 53070995L, "sha256 must be 64 hex characters")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", 53070995L,
        "sha256 must be 64 hex characters")]
    [InlineData(Sha, 0L, "'size' must be a positive byte count")]
    public async Task Check_StillValidatesTheManifest(string sha, long size, string expectedError)
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK, Json("1.3.0", "https://example.com/FastTranslation-Setup.exe", sha, size), 0));

        var result = await RunAsync(handler, new[] { SourceA }, Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.False(result.HasUpdate);
        Assert.Contains(expectedError, result.Detail);
    }

    [Fact]
    public async Task Check_RejectsManifestWhoseDownloadIsNotAnExe()
    {
        using var handler = new StubHandler(
            (SourceA, HttpStatusCode.OK,
                Json("1.3.0", "https://example.com/FastTranslation-Setup.zip", Sha, 53070995), 0));

        var result = await RunAsync(handler, new[] { SourceA }, Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("points at a .exe", result.Detail);
    }

    [Fact]
    public async Task Check_SingleSourceUpToDate_DoesNotStall()
    {
        using var handler = new StubHandler((SourceA, HttpStatusCode.OK, ValidJson("1.1.2"), 0));

        var started = Stopwatch.StartNew();
        var result = await RunAsync(handler, new[] { SourceA }, Current);
        started.Stop();

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(SourceA, result.SourceUrl);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), "took " + started.Elapsed.TotalSeconds + "s");
    }

    [Fact]
    public void Notice_UpToDate_NamesTheRunningVersion()
    {
        var notice = UpdateCheckNotice.UpToDate(Current);

        Assert.Equal("已经是最新版本", notice.Title);
        Assert.Contains("1.1.2", notice.Body);
        // 已是最新版本时没有任何可点的东西:弹窗只会显示一个失效按钮
        Assert.Null(notice.LinkUrl);
    }

    [Fact]
    public void Notice_Failed_OffersTheDownloadPageAsALink()
    {
        var notice = UpdateCheckNotice.Failed(UpdateChannel.ReleasesPageUrl);

        Assert.Equal("检查更新失败", notice.Title);
        Assert.Equal(UpdateChannel.ReleasesPageUrl, notice.LinkUrl);
        Assert.Contains("update.log", notice.Body);
        // URL 在弹窗里是可点击的链接,而不是硬塞进句子里的原始文本
        Assert.DoesNotContain(UpdateChannel.ReleasesPageUrl, notice.Body);
    }
}
