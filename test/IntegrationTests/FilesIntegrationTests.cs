// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Xunit.Abstractions;

namespace IntegrationTests;

/// <summary>
/// Integration tests for inbound file handling, covering the two things unit tests
/// structurally cannot reach: that <see cref="FileDownloader"/> is actually wired into the DI container the app
/// builds, and that its byte-fetch contract holds against a real Microsoft endpoint over a real network.
/// <para><b>What these do and do not prove.</b> High fidelity for the <em>contract</em> the downloader depends on:
/// an https URL fetched with a plain GET, streamed with <c>ResponseHeadersRead</c>, returning bytes or a clean 401.
/// Low fidelity for <em>provenance</em>: these URLs are not Teams download URLs, because no automated route mints one.
/// Most of these send no token. Their URLs that should be sent carry the query parameter of a pre-authorized URL only because,
/// without a SharePoint token, the downloader sends nothing else. Graph ignores it. The expiry tests send a stand-in
/// SharePoint token instead, which Graph rejects. **These must never be described as end-to-end file receive.** Manual e2e
/// remains the only evidence for that.</para>
/// <para>Graph is used purely as a conveniently stable first-party HTTP endpoint. No real token is sent and no Graph
/// application permission is required, so these run wherever the rest of the suite runs.</para>
/// </summary>
public class FilesIntegrationTests : IClassFixture<IntegrationTestFixture>
{
    private readonly IntegrationTestFixture _f;
    private readonly ITestOutputHelper _output;

    public FilesIntegrationTests(IntegrationTestFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _f.OutputHelper = output;
        _output = output;
    }

    // Public, unauthenticated, returns real bytes with a real content-type. Stands in for the "URL that serves the
    // file" half of the contract. It carries the query parameter of a pre-authorized URL, so the downloader sends it
    // without a SharePoint token.
    private static readonly Uri PublicBytesUrl = new("https://graph.microsoft.com/v1.0/$metadata?tempauth=not-a-real-tempauth");

    // Requires auth, so an unauthenticated GET is a genuine 401 from a live Microsoft service. Stands in for an
    // expired pre-authorized URL: it carries the same query parameter, with a stand-in grant that expired an hour ago.
    private static readonly Uri UnauthorizedUrl = new($"https://graph.microsoft.com/v1.0/me?tempauth={GrantExpiringAt(-60 * 60)}");

    // Needs a token and isn't pre-authorized, so the downloader sends it only with a SharePoint token. Graph rejects the
    // placeholder token with a real 401 and a JSON error code. Stands in for a download URL that needs the bot's token.
    private const string NeedsTokenUrl = "https://graph.microsoft.com/v1.0/me";

    private FileDownloader Downloader => _f.ServiceProvider.GetRequiredService<FileDownloader>();

    // A stand-in grant whose expiry is `secondsFromNow` away. It carries only an `exp` claim, between filler segments.
    internal static string GrantExpiringAt(int secondsFromNow)
    {
        string claims = JsonSerializer.Serialize(new
        {
            exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + secondsFromNow,
        });
        string claimsSegment = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Join('.', "x", claimsSegment, "x");
    }

    // A stand-in SharePoint token: an unsigned JWT whose `aud` is SharePoint's app ID, so the downloader sends it. Graph rejects it.
    internal static string SharePointTokenStandIn()
    {
        static string Segment(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return string.Join('.', Segment(new { alg = "none", typ = "JWT" }), Segment(new { aud = "00000003-0000-0ff1-ce00-000000000000" }), string.Empty);
    }

    // Opens `downloadUrl` on a bot turn's personal message with a SharePoint credential that returns a stand-in
    // SharePoint token, and returns what it threw.
    private async Task<TException> DownloadWithPlaceholderTokenAsync<TException>(Uri downloadUrl)
        where TException : Exception
    {
        List<(string Scope, string TenantId)> requests = [];
        SharePointCredential placeholder = new((scope, tenantId, _) =>
        {
            requests.Add((scope, tenantId));
            return Task.FromResult<string?>(SharePointTokenStandIn());
        });

        // The test collections don't run in parallel, so every download request counted here is this test's.
        List<object?> tokenTags = [];
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument == AppsTelemetry.FilesDownloadRequests)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == AppsTelemetry.Tags.FilesDownloadToken)
                {
                    tokenTags.Add(tag.Value);
                }
            }
        });
        listener.Start();

        TException ex = await Assert.ThrowsAsync<TException>(
            () => Downloader.OpenIncomingFileStreamAsync(
                ConversationType.Personal, downloadUrl, contentUrl: null, contentType: null, priorFetchSucceeded: false,
                credential: null, attachmentStyle: null, botApiCredential: null, sharePointCredential: placeholder,
                tenantId: "tenant-id", teamsTurn: true, CancellationToken.None));

        Assert.Equal(("https://graph.microsoft.com/.default", "tenant-id"), Assert.Single(requests));

        // The request went with the token, not on the no-token path a pre-authorized URL also allows.
        Assert.Equal(AppsTelemetry.FilesDownloadTokens.Sent, Assert.Single(tokenTags));
        return ex;
    }

    // No Timeout: this one performs no I/O, and xUnit only supports Timeout on async tests.
    [Fact]
    [Trait("Category", "Files")]
    public void FileDownloader_ResolvesFromTheContainerTheAppBuilds()
    {
        // Catches removal of `AddHttpClient<Files.FileDownloader>()`. TeamsBotApplication falls back to
        // FileDownloader.CreateDefault() silently and with no log, so a broken registration degrades to a
        // process-wide static HttpClient with no signal and every unit test still passing.
        FileDownloader downloader = _f.ServiceProvider.GetRequiredService<FileDownloader>();

        Assert.NotNull(downloader);

        // Typed clients are transient, so two resolutions are distinct instances. Asserting that rather than
        // singleton-ness documents the registration's actual lifetime instead of guessing at it.
        Assert.NotSame(downloader, _f.ServiceProvider.GetRequiredService<FileDownloader>());
        _output.WriteLine("FileDownloader resolved from DI container");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_FetchesRealBytesOverTheRealNetwork()
    {
        await using OpenedFileStream stream = await Downloader.OpenFileStreamAsync(
            ConversationType.Personal, PublicBytesUrl, contentType: null, priorFetchSucceeded: false, CancellationToken.None);

        // Reading only a prefix is deliberate: it proves HttpCompletionOption.ResponseHeadersRead really streams
        // rather than buffering the whole body, which a fake handler cannot demonstrate.
        byte[] head = new byte[64];
        int read = await stream.ReadAsync(head, CancellationToken.None);

        Assert.True(read > 0);
        Assert.Equal(PublicBytesUrl, stream.SourceUrl);

        // Resolved from the live response, not from the fallback. Real header casing and parameter handling.
        Assert.StartsWith("application/xml", stream.ContentType, StringComparison.OrdinalIgnoreCase);
        _output.WriteLine($"Fetched {read} bytes, contentType={stream.ContentType}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_MapsARealUnauthorizedResponseOntoFileUrlExpired()
    {
        // The failure mode this exists for: if the platform ever answered an expired URL with a redirect to a login
        // page, or 200 plus an HTML login body instead of 401, every mocked test would still pass and the downloader
        // would hand callers HTML as if it were the file. Only a live call can tell the difference.
        FileUrlExpiredException ex = await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal, UnauthorizedUrl, contentType: null, priorFetchSucceeded: false, CancellationToken.None));

        Assert.Equal(FileUrlExpiredReason.FirstFetch, ex.Reason);
        _output.WriteLine($"Live 401 mapped to FileUrlExpiredException: {ex.Reason}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_ReportsRereadWhenAPriorFetchSucceeded()
    {
        // Same live 401, opposite reason. Pins that the caller-supplied re-fetch state, not the response, chooses
        // between FirstFetch and Reread.
        FileUrlExpiredException ex = await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal, UnauthorizedUrl, contentType: null, priorFetchSucceeded: true, CancellationToken.None));

        Assert.Equal(FileUrlExpiredReason.Reread, ex.Reason);
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_MapsARealNotFoundResponseOntoFileDownload()
    {
        // An API version Graph doesn't have, so the live response is a 404 with a JSON error body.
        Uri notFound = new("https://graph.microsoft.com/v9.9/$metadata?tempauth=not-a-real-tempauth");

        FileDownloadException ex = await Assert.ThrowsAsync<FileDownloadException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal, notFound, contentType: null, priorFetchSucceeded: false, CancellationToken.None));

        Assert.Equal(FileDownloadReason.NotFound, ex.Reason);
        Assert.Equal(404, ex.Status);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal("ResourceNotFound", ex.ErrorCode);

        // The release threw HttpRequestException for this status, so existing catch blocks still see it.
        Assert.IsAssignableFrom<HttpRequestException>(ex);
        _output.WriteLine($"Live 404 mapped to FileDownloadException: {ex.Reason}, {ex.ErrorCode}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_StopsWithoutSendingAnything_WhenAUrlThatIsNotPreAuthorizedHasNoSharePointToken()
    {
        // This overload has no SharePoint credential. The `.invalid` host never resolves, so if the request were sent
        // the test would see the HTTP client's name-resolution error instead.
        Uri notPreAuthorized = new("https://files.invalid/personal/report.docx");

        FileSharePointTokenException ex = await Assert.ThrowsAsync<FileSharePointTokenException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal, notPreAuthorized, contentType: null, priorFetchSucceeded: false, CancellationToken.None));

        Assert.Equal(FileSharePointTokenReason.NoCredential, ex.Reason);
        Assert.Equal("cannot download file: this overload sends no SharePoint token; use IncomingFile.DownloadAsync", ex.Message);
        _output.WriteLine($"Stopped before the request: {ex.Reason}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_MapsARealUnauthorizedResponseOntoAccessDeniedForTheApp_WhenTheUrlsExpiryHasNotPassed()
    {
        FileAccessException ex = await DownloadWithPlaceholderTokenAsync<FileAccessException>(
            new Uri($"{NeedsTokenUrl}?tempauth={GrantExpiringAt(60 * 60)}"));

        // Sending the file again won't help, so it isn't FileUrlExpiredException. The error code comes from the live
        // JSON body.
        Assert.Equal(FileActor.App, ex.Actor);
        Assert.Equal(401, ex.Status);
        Assert.Equal("InvalidAuthenticationToken", ex.ErrorCode);
        _output.WriteLine($"Live 401 mapped to FileAccessException: {ex.Actor}, {ex.ErrorCode}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_MapsARealUnauthorizedResponseOntoFileUrlExpired_WhenTheUrlsExpiryHasPassed()
    {
        FileUrlExpiredException ex = await DownloadWithPlaceholderTokenAsync<FileUrlExpiredException>(
            new Uri($"{NeedsTokenUrl}?tempauth={GrantExpiringAt(-60 * 60)}"));

        Assert.Equal(FileUrlExpiredReason.FirstFetch, ex.Reason);
        _output.WriteLine($"Live 401 for a URL whose expiry has passed mapped to FileUrlExpiredException: {ex.Reason}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_MapsARealUnauthorizedResponseOntoAccessDeniedForTheApp_WhenTheUrlHasNoExpiry()
    {
        // Only a known expiry is reported as expired.
        FileAccessException ex = await DownloadWithPlaceholderTokenAsync<FileAccessException>(new Uri(NeedsTokenUrl));

        Assert.Equal(FileActor.App, ex.Actor);
        Assert.Equal(401, ex.Status);
        _output.WriteLine($"Live 401 for a URL with no expiry mapped to FileAccessException: {ex.Actor}, {ex.ErrorCode}");
    }

    [Fact(Timeout = 15000)]
    [Trait("Category", "Files")]
    public async Task OpenFileStream_RejectsUnsupportedScopesAndNonHttpsUrls_BeforeAnyNetworkCall()
    {
        // A bot reads a file from its pre-authorized URL only in personal scope, so a group chat throws; only an agentic user's turn reads files there, through Graph. This pins the current behaviour so it has to change deliberately rather than by accident.
        FileScopeNotSupportedException scopeEx = await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.GroupChat, PublicBytesUrl, contentType: null, priorFetchSucceeded: false, CancellationToken.None));
        Assert.Equal(ConversationType.GroupChat, scopeEx.Scope);

        InvalidOperationException httpEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal, new Uri("http://graph.microsoft.com/v1.0/$metadata"), contentType: null, priorFetchSucceeded: false, CancellationToken.None));
        Assert.Contains("must use https", httpEx.Message, StringComparison.Ordinal);
    }
}
