// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Diagnostics;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// What a download request whose status isn't a success throws, and what it records.
/// <para>The fixtures cover a <c>401</c> or <c>403</c> with an HTML body and no error code, a <c>401</c> with <c>unauthenticated</c> in a JSON body, and other statuses.</para>
/// </summary>
public partial class FileDownloaderSharePointTests
{
    private const string Html = "text/html; charset=utf-8";
    private const string JsonWithMetadata = "application/json; odata.metadata=minimal";
    private const string ServiceMessage = "not-a-real-service-message";
    private const string GrantParameter = "tempauth";

    public static TheoryData<string> UrlsWithNoExpiryThatCanBeRead => new()
    {
        DownloadUrl.AbsoluteUri,
        DownloadUrl.AbsoluteUri + "&tempauth=not.a.real.grant",
        DownloadUrl.AbsoluteUri + "&tempauth=x." + Base64Url("{\"aud\":\"x\"}") + ".x",
    };

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 60)]
    [InlineData(HttpStatusCode.Forbidden, 60)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task ThrowsAccessDeniedForTheApp_OnA401Or403_WhenTheUrlsExpiryHasNotPassed_WithoutReadingAnHtmlBody(HttpStatusCode status, int minutesFromNow)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        Uri url = UrlExpiringAt(minutesFromNow);
        StatusHandler handler = new(status);

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(() => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant, url));

        Assert.Equal(FileActor.App, error.Actor);
        Assert.Equal((int)status, error.Status);
        Assert.Null(error.Details);
        Assert.Null(error.ErrorCode);
        Assert.Equal(
            $"cannot download file: SharePoint refused the request for the app (status {(int)status}). The download URL hasn't expired, so sending the file again likely won't help.",
            error.Message);

        // One request, never retried. SharePoint's HTML body is released unread.
        (Uri? sentTo, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(url, sentTo);
        Assert.Equal(Sent, authorization);
        Assert.False(handler.Body!.Read);
        Assert.True(handler.Body.Released);

        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: true,
            status: (int)status,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Refused,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Fresh);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(-1)]
    public async Task ThrowsUrlExpired_OnA401_WhenTheUrlsExpiryHasPassed(int minutesFromNow)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.Unauthorized), CredentialOfKind(Certificate), FileTenant, UrlExpiringAt(minutesFromNow)));

        Assert.Equal(FileUrlExpiredReason.FirstFetch, error.Reason);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: true,
            status: 401,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Expired,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Expired);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>A URL with no access grant, a grant that can't be decoded, or a grant with no expiry.</summary>
    [Theory]
    [MemberData(nameof(UrlsWithNoExpiryThatCanBeRead))]
    public async Task ThrowsAccessDeniedForTheApp_NotUrlExpired_OnA403_WhenTheUrlHasNoExpiryThatCanBeRead_AndRecordsItsExpiryAsUnknown(string url)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.Forbidden), CredentialOfKind(Certificate), FileTenant, new Uri(url)));

        Assert.Equal(FileActor.App, error.Actor);
        Assert.Equal(403, error.Status);
        Assert.Equal(
            "cannot download file: SharePoint refused the request for the app (status 403). The download URL's expiry couldn't be read, so it isn't known to have expired. If the file wasn't sent recently, it may have to be sent again.",
            error.Message);

        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: url.Contains("tempauth=", StringComparison.Ordinal),
            status: 403,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Refused,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Unknown);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>Each URL expires an hour from now, so its <c>401</c> is refused only if the decoder reads the expiry.</summary>
    [Theory]
    [InlineData("an exp held as a digit-only string")]
    [InlineData("an array segment before the claims")]
    [InlineData("a + that query parsing turns into a space")]
    public async Task ReadsAnExpiryInAShapeTheDecoderWorksAround_SoA401IsRefused(string shape)
    {
        using SpanCapture capture = new();
        string exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        // Standard base64, so the claims segment has a `+`.
        string standardClaims = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"aud\":\"x\",\"exp\":{exp},\"pad\":\"~~~???\"}}"));
        Assert.Contains("+", standardClaims, StringComparison.Ordinal);

        string grant = shape switch
        {
            "an exp held as a digit-only string" => $"x.{Base64Url($"{{\"exp\":\"{exp}\"}}")}.x",
            "an array segment before the claims" => $"{Base64Url("[\"exp\",\"aud\"]")}.{Base64Url($"{{\"exp\":{exp}}}")}.x",
            _ => $"x.{standardClaims}.x",
        };

        // Left unencoded, so a `+` arrives as a space.
        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.Unauthorized), CredentialOfKind(Certificate), FileTenant, new Uri($"{DownloadUrl.AbsoluteUri}&{GrantParameter}={grant}")));

        Assert.Equal(FileActor.App, error.Actor);
        Assert.Equal(AppsTelemetry.FilesDownloadUrlExpiry.Fresh, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadUrlExpired));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "tempauth")]
    [InlineData(HttpStatusCode.Forbidden, "tempauth")]
    [InlineData(HttpStatusCode.Unauthorized, "TempAuth")]
    public async Task ThrowsAccessDeniedForTheApp_ForAPreAuthorizedUrl_WhenItsExpiryIsAnHourFromNow(HttpStatusCode status, string parameterName)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        Uri url = PreAuthorizedUrlExpiringAt(60, parameterName);

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new StatusHandler(status), CredentialOfKind(Certificate), FileTenant, url));

        Assert.Equal(FileActor.App, error.Actor);
        Assert.Equal((int)status, error.Status);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: true,
            status: (int)status,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Refused,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Fresh);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(-1)]
    public async Task ThrowsUrlExpired_ForAPreAuthorizedUrl_WhenItsExpiryHasPassed(int minutesFromNow)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.Unauthorized), CredentialOfKind(Certificate), FileTenant, PreAuthorizedUrlExpiringAt(minutesFromNow)));

        Assert.Equal(FileUrlExpiredReason.FirstFetch, error.Reason);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: true,
            status: 401,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Expired,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Expired);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task ThrowsUrlExpired_WithReasonReread_WhenAnEarlierReadThroughTheHandleSucceeded()
    {
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.Unauthorized)));

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(() => downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            UrlExpiringAt(-60),
            contentUrl: null,
            contentType: null,
            priorFetchSucceeded: true,
            credential: null,
            AttachmentStyle.File,
            botApiCredential: null,
            CredentialOfKind(Certificate),
            FileTenant,
            teamsTurn: true,
            CancellationToken.None));

        Assert.Equal(FileUrlExpiredReason.Reread, error.Reason);
    }

    /// <summary>With no token sent, a <c>401</c> or <c>403</c> means the URL expired unless its grant shows it's still valid.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    public async Task ThrowsUrlExpired_WithoutAToken_WhenThePreAuthorizedGrantCannotBeRead(HttpStatusCode status, bool priorFetchSucceeded)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        FileDownloader downloader = new(new HttpClient(new StatusHandler(status)));

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(() => downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            PreAuthorizedUrl,
            contentUrl: null,
            contentType: null,
            priorFetchSucceeded,
            credential: null,
            AttachmentStyle.File,
            botApiCredential: null,
            CredentialOfKind(Telemetry.AuthCredentialKinds.None),
            FileTenant,
            teamsTurn: true,
            CancellationToken.None));

        Assert.Equal(priorFetchSucceeded ? FileUrlExpiredReason.Reread : FileUrlExpiredReason.FirstFetch, error.Reason);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.NotSent,
            AppsTelemetry.FilesDownloadNoTokenReasons.NoCredential,
            Telemetry.AuthCredentialKinds.None,
            preAuthorized: true,
            status: (int)status,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Expired,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Unknown);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task ThrowsAccessDeniedForTheApp_WithoutAToken_WhenThePreAuthorizedGrantIsFresh()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.Unauthorized), CredentialOfKind(Telemetry.AuthCredentialKinds.None), FileTenant, PreAuthorizedUrlExpiringAt(60)));

        Assert.Equal(FileActor.App, error.Actor);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.NotSent,
            AppsTelemetry.FilesDownloadNoTokenReasons.NoCredential,
            Telemetry.AuthCredentialKinds.None,
            preAuthorized: true,
            status: 401,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.Refused,
            urlExpired: AppsTelemetry.FilesDownloadUrlExpiry.Fresh);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>A blank <c>Retry-After</c> counts as none.</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, null, FileDownloadReason.NotFound, AppsTelemetry.FilesDownloadErrorReasons.NotFound)]
    [InlineData(HttpStatusCode.NotFound, "30", FileDownloadReason.NotFound, AppsTelemetry.FilesDownloadErrorReasons.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, null, FileDownloadReason.Throttled, AppsTelemetry.FilesDownloadErrorReasons.Throttled)]
    [InlineData(HttpStatusCode.TooManyRequests, "30", FileDownloadReason.Throttled, AppsTelemetry.FilesDownloadErrorReasons.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "30", FileDownloadReason.Throttled, AppsTelemetry.FilesDownloadErrorReasons.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Wed, 11 Nov 2026 12:00:00 GMT", FileDownloadReason.Throttled, AppsTelemetry.FilesDownloadErrorReasons.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, " ", FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, null, FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.BadGateway, "30", FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.BadRequest, null, FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.Conflict, null, FileDownloadReason.Failed, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    public async Task ThrowsFileDownload_WithAReasonAndRetryAfter_OnAnyOtherStatus(HttpStatusCode status, string? retryAfter, FileDownloadReason reason, string errorReason)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        StatusHandler handler = new(status, retryAfter);

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant, UrlExpiringAt(60)));

        // Still the HttpRequestException a v2.2.1 caller catches, and not a FileException.
        Assert.IsAssignableFrom<HttpRequestException>(error);
        Assert.IsNotAssignableFrom<FileException>(error);
        Assert.Equal(reason, error.Reason);
        Assert.Equal((int)status, error.Status);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(string.IsNullOrWhiteSpace(retryAfter) ? null : retryAfter, error.RetryAfter);
        Assert.Single(handler.Calls);
        Assert.False(handler.Body!.Read);

        // The URL's expiry is read only after a 401 or 403.
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, preAuthorized: true, status: (int)status, errorReason: errorReason);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task IsCaughtAsAFileException_OnARefusedRequest()
    {
        Exception? caught = null;

        try
        {
            await OpenAsync(new StatusHandler(HttpStatusCode.Forbidden, retryAfter: "120"), CredentialOfKind(Certificate), FileTenant, UrlExpiringAt(60));
        }
        catch (FileException ex)
        {
            caught = ex;
        }

        FileAccessException error = Assert.IsType<FileAccessException>(caught);
        Assert.Equal((FileActor.App, 403), (error.Actor, error.Status));
    }

    [Fact]
    public async Task SaysWhenToRetry_AThrottledRequest()
    {
        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.TooManyRequests, retryAfter: "30"), CredentialOfKind(Certificate), FileTenant));

        Assert.Equal("cannot download file: the request was throttled (status 429). Retry after 30 seconds.", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false, "itemNotFound", FileDownloadReason.NotFound)]
    public async Task KeepsAJsonBodysErrorCode_OnTheErrorAndTheSpan_ButNotTheCounter_AndNeverTheBody(HttpStatusCode status, bool withExpiry, string code, FileDownloadReason reason)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        StatusHandler handler = new(status, contentType: JsonWithMetadata, body: ServiceError(code));

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant, withExpiry ? UrlExpiringAt(60) : DownloadUrl));

        Assert.Equal(reason, error.Reason);
        Assert.Equal(code, error.ErrorCode);
        Assert.Contains($"(status {(int)status}, code {code})", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceMessage, error.Message, StringComparison.Ordinal);
        Assert.True(handler.Body!.Read);
        Assert.Equal(code, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadErrorCode));
        Assert.False(requests.SingleRequest().ContainsKey(AppsTelemetry.Tags.FilesDownloadErrorCode));
    }

    [Fact]
    public async Task KeepsAJsonBodysErrorCode_AsTheErrorCode_OnARefusedRequest_AndOnTheSpan_ButNotTheCounter_AndNeverTheBody()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        StatusHandler handler = new(HttpStatusCode.Unauthorized, contentType: JsonWithMetadata, body: ServiceError("unauthenticated"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant, UrlExpiringAt(60)));

        Assert.Equal((FileActor.App, 401, "unauthenticated"), (error.Actor, error.Status, error.ErrorCode));
        Assert.Null(error.Details);
        Assert.Contains("(status 401, code unauthenticated)", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceMessage, error.Message, StringComparison.Ordinal);
        Assert.True(handler.Body!.Read);
        Assert.Equal("unauthenticated", Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadErrorCode));
        Assert.False(requests.SingleRequest().ContainsKey(AppsTelemetry.Tags.FilesDownloadErrorCode));
    }

    [Fact]
    public async Task RecordsNoErrorCode_ForAJsonBodyThatIsntAServiceError()
    {
        using SpanCapture capture = new();

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.NotFound, contentType: JsonWithMetadata, body: "[1, 2, 3]"), CredentialOfKind(Certificate), FileTenant));

        Assert.Equal(FileDownloadReason.NotFound, error.Reason);
        Assert.Null(error.ErrorCode);
        Assert.Null(Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadErrorCode));
    }

    /// <summary>The SDK reads at most 2048 bytes of an error body, so a longer one can't be parsed either.</summary>
    [Theory]
    [InlineData("isn't valid JSON")]
    [InlineData("runs past the 2048 bytes the SDK reads")]
    public async Task RecordsNoErrorCode_AndStillThrowsByTheStatus_WhenAJsonBodyCantBeRead(string jsonBody)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        string body = jsonBody == "isn't valid JSON"
            ? "{\"error\":{\"code\":\"itemNotFound\""
            : $"{{\"error\":{{\"code\":\"itemNotFound\"}},\"pad\":\"{new string('x', 3000)}\"}}";
        StatusHandler handler = new(HttpStatusCode.NotFound, contentType: JsonWithMetadata, body: body);

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant));

        Assert.Equal(FileDownloadReason.NotFound, error.Reason);
        Assert.Equal(404, error.Status);
        Assert.Null(error.ErrorCode);
        Assert.True(handler.Body!.Read);

        // No files.download.error_code on the span.
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            status: 404,
            errorReason: AppsTelemetry.FilesDownloadErrorReasons.NotFound);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task StopsWaitingOnAJsonBodyThatStalls_AndThrowsByTheStatus()
    {
        using DownloadRequests requests = new();
        StalledBodyHandler handler = new();

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate), FileTenant, errorBodyTimeout: TimeSpan.FromMilliseconds(50)))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(FileDownloadReason.NotFound, error.Reason);
        Assert.Equal(404, error.Status);
        Assert.Null(error.ErrorCode);
        Assert.Equal(
            DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, status: 404, errorReason: AppsTelemetry.FilesDownloadErrorReasons.NotFound),
            requests.SingleRequest());
    }

    [Fact]
    public async Task ThrowsCancellation_WhenTheCallerCancelsWhileAJsonBodyStalls()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OpenAsync(new StalledBodyHandler(), CredentialOfKind(Certificate), FileTenant, cancellationToken: cts.Token, errorBodyTimeout: Timeout.InfiniteTimeSpan))
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Answers a 404 whose JSON body sends part of itself and then nothing more, until the read is cancelled.</summary>
    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StreamContent(new StalledStream(Encoding.UTF8.GetBytes("{\"error\":{\"code\":\"itemNotFound\""))) { Headers = { ContentType = MediaTypeHeaderValue.Parse(JsonWithMetadata) } },
            });

        private sealed class StalledStream(byte[] first) : MemoryStream(first)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    return read;
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return 0;
            }
        }
    }

    [Fact]
    public async Task KeepsAJsonBodysErrorCode_OnTheError_WhenNoSpanIsRecorded()
    {
        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new StatusHandler(HttpStatusCode.NotFound, contentType: JsonWithMetadata, body: ServiceError("itemNotFound")), CredentialOfKind(Certificate), FileTenant));

        Assert.Equal(FileDownloadReason.NotFound, error.Reason);
        Assert.Equal("itemNotFound", error.ErrorCode);
    }

    /// <summary>
    /// The release threw <see cref="HttpRequestException"/> for these statuses, so an existing <c>catch (HttpRequestException)</c> still catches them, with the status.
    /// <c>catch (FileException)</c> doesn't, as it didn't in the release.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task IsAnHttpRequestException_WithItsStatus_ButNotAFileException(HttpStatusCode status)
    {
        HttpRequestException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new StatusHandler(status), CredentialOfKind(Certificate), FileTenant, DownloadUrl));

        Assert.Equal(status, error.StatusCode);
        Assert.False(typeof(FileException).IsAssignableFrom(error.GetType()));
    }

    [Fact]
    public async Task NeverRecordsTheUrl_ItsAccessGrant_TheTokenOrTheBody_OnTheSpans_TheCounter_TheErrorOrTheLog()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        RecordingLogger logger = new();
        Uri url = UrlExpiringAt(60);
        string grant = url.Query.Split('&').Single(pair => pair.StartsWith($"{GrantParameter}=", StringComparison.Ordinal))[$"{GrantParameter}=".Length..];
        StatusHandler handler = new(HttpStatusCode.Unauthorized, contentType: JsonWithMetadata, body: ServiceError("unauthenticated"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(handler, CredentialOfKind(Certificate, NotARealToken), FileTenant, url, logger));

        string[] recorded = [.. RecordedValues(capture, requests), error.Message, .. logger.AllMessages];
        string[] segments = grant.Split('.');

        // The host is in the token's scope by design. The path and query are what carry the file and its access grant.
        Assert.All(
            new[] { NotARealToken, grant, segments[1], ServiceMessage, "/personal/", "UniqueId", GrantParameter },
            secret => Assert.All(recorded, value => Assert.DoesNotContain(secret, value, StringComparison.Ordinal)));
    }

    /// <summary>A download URL whose stand-in <c>tempauth</c> grant, with a numeric <c>exp</c>, expires <paramref name="minutesFromNow"/> from now.</summary>
    private static Uri UrlExpiringAt(int minutesFromNow)
    {
        string exp = DateTimeOffset.UtcNow.AddMinutes(minutesFromNow).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        return new Uri($"{DownloadUrl.AbsoluteUri}&{GrantParameter}=x.{Base64Url($"{{\"exp\":{exp}}}")}.x");
    }

    /// <summary>A download URL whose stand-in grant, with <c>exp</c> a digit-only string, expires <paramref name="minutesFromNow"/> from now.</summary>
    private static Uri PreAuthorizedUrlExpiringAt(int minutesFromNow, string parameterName = GrantParameter)
    {
        string exp = DateTimeOffset.UtcNow.AddMinutes(minutesFromNow).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        return new Uri($"{DownloadUrl.AbsoluteUri}&{parameterName}=x.{Base64Url($"{{\"exp\":\"{exp}\"}}")}.x");
    }

    private static string ServiceError(string code) => $"{{\"error\":{{\"code\":\"{code}\",\"message\":\"{ServiceMessage}\"}}}}";

    /// <summary>Answers every request with one status and body, and records each request and whether the body was read.</summary>
    private sealed class StatusHandler(
        HttpStatusCode status,
        string? retryAfter = null,
        string contentType = Html,
        string body = "<html><body>Access denied</body></html>") : HttpMessageHandler
    {
        public List<(Uri? Url, string? Authorization)> Calls { get; } = [];

        /// <summary>The last response's body.</summary>
        public TrackedBody? Body { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri, request.Headers.Authorization?.ToString()));
            Body = new TrackedBody(body, contentType);
            HttpResponseMessage response = new(status) { Content = Body, RequestMessage = request };

            if (retryAfter is not null)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return Task.FromResult(response);
        }
    }

    /// <summary>A response body that records whether it was read and whether it was released.</summary>
    private sealed class TrackedBody : HttpContent
    {
        private readonly byte[] _bytes;

        public TrackedBody(string body, string contentType)
        {
            _bytes = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        public bool Read { get; private set; }

        public bool Released { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Read = true;
            return stream.WriteAsync(_bytes).AsTask();
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            Read = true;
            return Task.FromResult<Stream>(new MemoryStream(_bytes));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            Released = true;
            base.Dispose(disposing);
        }
    }
}
