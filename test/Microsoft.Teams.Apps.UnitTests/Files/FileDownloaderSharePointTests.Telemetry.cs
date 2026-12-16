// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Moq;

namespace Microsoft.Teams.Apps.UnitTests.Files;

public partial class FileDownloaderSharePointTests
{
    // ── Telemetry: each download's files.download span and teams.files.download.requests measurement, and the auth.outbound span of its token request ──

    private const string Certificate = Telemetry.AuthCredentialKinds.Certificate;
    private const string FileTenant = "file-tenant";
    // A SharePoint token whose subject isn't real. Only the payload is read.
    private const string NotARealToken = "eyJhbGciOiJSUzI1NiJ9.eyJhdWQiOiIwMDAwMDAwMy0wMDAwLTBmZjEtY2UwMC0wMDAwMDAwMDAwMDAiLCJzdWIiOiJub3QtYS1yZWFsLXNoYXJlcG9pbnQtdG9rZW4ifQ.sig";

    private static readonly Uri PreAuthorizedUrl = new("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1&tempauth=not-a-real-url-credential");

    [Theory]
    [InlineData(FileTenant, AppsTelemetry.AuthTenantSources.Attachment)]
    [InlineData(null, AppsTelemetry.AuthTenantSources.Conversation)]
    public async Task RecordsEachDownload_WithTheCredentialItUsed_AndWhereTheTenantCameFrom(string? tenantId, string tenantSource)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), CredentialOfKind(Certificate, conversationTenantId: "conversation-tenant"), tenantId);

        Activity download = Assert.Single(capture.FilesDownload());
        Activity outbound = Assert.Single(capture.AuthOutbound());
        Assert.Equal(ActivityKind.Internal, download.Kind);
        Assert.Equal(download.SpanId, outbound.ParentSpanId);
        Assert.Equal(DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent), TagsOf(download));
        Assert.Equal(OutboundTags(tenantSource, AppsTelemetry.AuthTokenResults.Acquired), TagsOf(outbound));
        Assert.Equal(DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent), requests.SingleRequest());
    }

    /// <summary>
    /// A bot without a credential for file downloads, such as one with only a client secret, never requests a token, and sends a pre-authorized URL without one.
    /// The SDK builds its credential with the kind <c>none</c>. An unexpected activity, such as an agentic recipient with no agentic app ID, has no credential at all,
    /// and its pre-authorized URL is still sent, so the download isn't stopped.
    /// </summary>
    [Theory]
    [InlineData(true, AppsTelemetry.FilesDownloadNoTokenReasons.NoCredential)]
    [InlineData(false, AppsTelemetry.FilesDownloadNoTokenReasons.UnexpectedActivity)]
    public async Task RecordsWhyThereWasNoToken_WhenTheBotHasNoCredentialSharePointAccepts_OrTheActivityIsUnexpected(bool credentialOfKindNone, string noTokenReason)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        List<(string Scope, string TenantId)> calls = [];
        SharePointCredential? credential = credentialOfKindNone ? CredentialOfKind(Telemetry.AuthCredentialKinds.None, calls: calls) : null;

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), credential, FileTenant, PreAuthorizedUrl);

        Assert.Empty(calls);
        Assert.Empty(capture.AuthOutbound());
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.NotSent,
            noTokenReason,
            Telemetry.AuthCredentialKinds.None,
            preAuthorized: true);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    private static readonly Uri AgenticContentUrl = new("https://contoso.sharepoint.com/personal/a/Documents/report.pdf");

    private static readonly GraphCredential AgenticUserGraph = new(FileActor.AgenticUser, _ => Task.FromResult<string?>("not-a-real-graph-token"));

    /// <summary>Open a file on an agentic user's turn in <c>personal</c>, with a sharing link when <paramref name="link"/> is given.</summary>
    private static Task<OpenedFileStream> OpenAgenticAsync(HttpMessageHandler handler, Uri? link = null, SharePointCredential? sharePoint = null, CancellationToken cancellationToken = default)
        => new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            link,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            AgenticUserGraph,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePoint,
            tenantId: null,
            teamsTurn: true,
            cancellationToken);

    /// <summary>
    /// An agentic user's turn reads the file through Graph, and records that read with its route: <c>link</c> through the card's sharing link, <c>content_url</c> otherwise.
    /// The bot's SharePoint token is never requested.
    /// </summary>
    [Theory]
    [InlineData(false, AppsTelemetry.FilesDownloadRoutes.ContentUrl)]
    [InlineData(true, AppsTelemetry.FilesDownloadRoutes.Link)]
    public async Task RecordsAnAgenticUsersGraphRead_WithItsRoute(bool hasLink, string route)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAgenticAsync(new RecordingHandler(), hasLink ? DownloadUrl : null, CredentialOfKind(Certificate, calls: calls));

        Assert.Empty(calls);
        Assert.Empty(capture.AuthOutbound());
        Dictionary<string, object?> expected = new()
        {
            [AppsTelemetry.Tags.FilesDownloadRoute] = route,
            [AppsTelemetry.Tags.HttpResponseStatusCode] = 200,
        };
        Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(ActivityKind.Internal, download.Kind);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>
    /// A refused agentic user read puts the service's error code on the span only, and records neither a message, an exception nor the service's text.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, AppsTelemetry.FilesDownloadErrorReasons.Refused)]
    [InlineData(HttpStatusCode.Unauthorized, AppsTelemetry.FilesDownloadErrorReasons.Refused)]
    [InlineData(HttpStatusCode.NotFound, AppsTelemetry.FilesDownloadErrorReasons.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, AppsTelemetry.FilesDownloadErrorReasons.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AppsTelemetry.FilesDownloadErrorReasons.Throttled, "30")]
    [InlineData(HttpStatusCode.ServiceUnavailable, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    [InlineData(HttpStatusCode.Conflict, AppsTelemetry.FilesDownloadErrorReasons.Failed)]
    public async Task RecordsAFailedAgenticUsersGraphRead_WithTheCodeOnTheSpanOnly_AndNoMessage(HttpStatusCode status, string errorReason, string? retryAfter = null)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        JsonErrorHandler handler = new(status, """{"error":{"code":"itemNotFound","message":"The resource could not be found."}}""", retryAfter);

        await Assert.ThrowsAnyAsync<Exception>(() => OpenAgenticAsync(handler));

        Dictionary<string, object?> counted = new()
        {
            [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.ContentUrl,
            [AppsTelemetry.Tags.HttpResponseStatusCode] = (int)status,
            [AppsTelemetry.Tags.FilesDownloadErrorReason] = errorReason,
        };
        Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(new Dictionary<string, object?>(counted) { [AppsTelemetry.Tags.FilesDownloadErrorCode] = "itemNotFound" }, TagsOf(download));
        Assert.Equal(counted, requests.SingleRequest());
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Null(download.StatusDescription);
        Assert.Empty(download.Events);
        Assert.DoesNotContain(RecordedValues(capture, requests), value => value.Contains("could not be found", StringComparison.Ordinal));
    }

    /// <summary>A sharing link read and its fallback that both fail record the fallback read's outcome and the link's status on the span, count each request under its own route, and never record the link, its encoded form, the token, the service's text or the error's message.</summary>
    [Fact]
    public async Task RecordsAFailedFallback_WithoutTheLinkTheTokenOrTheMessage()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        LinkThenContentUrlHandler handler = new(
            (HttpStatusCode.NotFound, """{"error":{"code":"itemNotFound","message":"The resource could not be found."}}"""),
            (HttpStatusCode.Forbidden, """{"error":{"code":"accessDenied","message":"Access is denied to this resource."}}"""));

        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => OpenAgenticAsync(handler, DownloadUrl));

        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                [AppsTelemetry.Tags.FilesDownloadLinkStatus] = 404,
                [AppsTelemetry.Tags.HttpResponseStatusCode] = 403,
                [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.Refused,
                [AppsTelemetry.Tags.FilesDownloadErrorCode] = "accessDenied",
            },
            TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(
            [
                new Dictionary<string, object?>
                {
                    [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Link,
                    [AppsTelemetry.Tags.HttpResponseStatusCode] = 404,
                    [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.NotFound,
                },
                new Dictionary<string, object?>
                {
                    [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                    [AppsTelemetry.Tags.HttpResponseStatusCode] = 403,
                    [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.Refused,
                },
            ],
            requests.Measurements.Select(m => m.Tags));
        Assert.All(RecordedValues(capture, requests), value =>
        {
            Assert.DoesNotContain(DownloadUrl.Host, value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("u!", value, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-real-graph-token", value, StringComparison.Ordinal);
            Assert.DoesNotContain("could not be found", value, StringComparison.Ordinal);
            Assert.DoesNotContain("is denied", value, StringComparison.Ordinal);
            Assert.DoesNotContain(error.Message, value, StringComparison.Ordinal);
        });
    }

    /// <summary>A sharing link read refused with a 401 doesn't fall back, and records the link route and the service's code on the span only.</summary>
    [Fact]
    public async Task RecordsARefusedSharingLinkRead_ThatDoesNotFallBack()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        JsonErrorHandler handler = new(HttpStatusCode.Unauthorized, """{"error":{"code":"unauthenticated","message":"Not signed in."}}""");

        await Assert.ThrowsAsync<FileAccessException>(() => OpenAgenticAsync(handler, DownloadUrl));

        Dictionary<string, object?> counted = new()
        {
            [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Link,
            [AppsTelemetry.Tags.HttpResponseStatusCode] = 401,
            [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.Refused,
        };
        Assert.Equal(new Dictionary<string, object?>(counted) { [AppsTelemetry.Tags.FilesDownloadErrorCode] = "unauthenticated" }, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(counted, requests.SingleRequest());
    }

    /// <summary>Answers the sharing link read and the <c>contentUrl</c> read each with its own status and JSON error body.</summary>
    private sealed class LinkThenContentUrlHandler((HttpStatusCode Status, string Body) link, (HttpStatusCode Status, string Body) contentUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            (HttpStatusCode status, string body) = request.RequestUri == GraphShare.BuildDriveItemContentUrl(DownloadUrl) ? link : contentUrl;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request });
        }
    }

    /// <summary>A code at the 64-character limit is recorded on the span, and one past it isn't.</summary>
    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task RecordsAnErrorCode_OnlyWithinTheLengthLimit(int length, bool kept)
    {
        using SpanCapture capture = new();
        string code = new('a', length);

        await Assert.ThrowsAsync<FileAccessException>(() => OpenAgenticAsync(new JsonErrorHandler(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"" + code + "\"}}")));

        Dictionary<string, object?> tags = TagsOf(Assert.Single(capture.FilesDownload()));
        Assert.Equal(kept ? code : null, tags.TryGetValue(AppsTelemetry.Tags.FilesDownloadErrorCode, out object? recorded) ? recorded : null);
    }

    /// <summary>An <c>error.code</c> that isn't shaped like a code isn't recorded on the span.</summary>
    [Fact]
    public async Task RecordsNoErrorCode_ThatIsNotShapedLikeOne()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync<FileAccessException>(() => OpenAgenticAsync(new JsonErrorHandler(HttpStatusCode.Forbidden, """{"error":{"code":"u!c2VjcmV0\nx"}}""")));

        Assert.False(TagsOf(Assert.Single(capture.FilesDownload())).ContainsKey(AppsTelemetry.Tags.FilesDownloadErrorCode));
        Assert.DoesNotContain(RecordedValues(capture, requests), value => value.Contains("c2VjcmV0", StringComparison.Ordinal));
    }

    /// <summary>An agentic user read that gets no response records why: the caller gave up, or the request failed on the way.</summary>
    [Theory]
    [InlineData(true, AppsTelemetry.FilesDownloadErrorReasons.Cancelled)]
    [InlineData(false, AppsTelemetry.FilesDownloadErrorReasons.Network)]
    public async Task RecordsAnAgenticUsersGraphRead_ThatGotNoResponse(bool callerCancels, string errorReason)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        using CancellationTokenSource cancel = new();
        HttpMessageHandler handler = callerCancels ? new CancellingHandler(cancel) : new UnansweredHandler();

        await Assert.ThrowsAnyAsync<Exception>(() => OpenAgenticAsync(handler, cancellationToken: callerCancels ? cancel.Token : default));

        Dictionary<string, object?> expected = new()
        {
            [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.ContentUrl,
            [AppsTelemetry.Tags.FilesDownloadErrorReason] = errorReason,
        };
        Assert.Equal(expected, requests.SingleRequest());
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
    }

    /// <summary>When the agentic user's token can't be acquired, no request is counted, and the failed span still says which read it was.</summary>
    [Fact]
    public async Task RecordsTheRoute_OnASpanThatFailedBeforeAnyRequest()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        GraphCredential throwing = new(FileActor.AgenticUser, _ => throw new InvalidOperationException("AADSTS82022"));

        await Assert.ThrowsAsync<FileCredentialException>(() => new FileDownloader(new HttpClient(new RecordingHandler())).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            throwing,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            CancellationToken.None));

        Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(new Dictionary<string, object?> { [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.ContentUrl }, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Empty(download.Events);
        Assert.Empty(requests.Measurements);
    }

    /// <summary>A caller who already gave up gets no token acquired and no request sent, and nothing is counted.</summary>
    [Fact]
    public async Task SendsAndCountsNothing_WhenTheCallerHasAlreadyCancelled()
    {
        using DownloadRequests requests = new();
        using CancellationTokenSource cancel = new();
        await cancel.CancelAsync();
        RecordingHandler handler = new();
        int acquisitions = 0;
        GraphCredential counting = new(FileActor.AgenticUser, _ =>
        {
            acquisitions++;
            return Task.FromResult<string?>("not-a-real-graph-token");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            counting,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));

        Assert.Equal(0, acquisitions);
        Assert.Empty(handler.Calls);
        Assert.Empty(requests.Measurements);
    }

    /// <summary>A caller who gives up while the token is acquired is sent no request, and nothing is counted.</summary>
    [Fact]
    public async Task SendsAndCountsNothing_WhenTheCallerCancelsWhileTheTokenIsAcquired()
    {
        using DownloadRequests requests = new();
        using CancellationTokenSource cancel = new();
        RecordingHandler handler = new();
        GraphCredential cancelling = new(FileActor.AgenticUser, async _ =>
        {
            await cancel.CancelAsync();
            return "not-a-real-graph-token";
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            cancelling,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));

        Assert.Empty(handler.Calls);
        Assert.Empty(requests.Measurements);
    }

    /// <summary>Answers the sharing link read with a 403, and the <c>contentUrl</c> read with bytes, or fails it before a response.</summary>
    private sealed class LinkRefusedHandler(bool contentUrlAnswers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == GraphShare.BuildDriveItemContentUrl(DownloadUrl))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"error":{"code":"accessDenied","message":"Access denied."}}""", Encoding.UTF8, "application/json"),
                    RequestMessage = request,
                });
            }

            return contentUrlAnswers
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("bytes"), RequestMessage = request })
                : Task.FromException<HttpResponseMessage>(new HttpRequestException("not-a-real-connection-failure"));
        }
    }

    /// <summary>
    /// After a failed link read, the span describes only the fallback read, plus the link read's status, and each request is counted under its own route.
    /// </summary>
    [Fact]
    public async Task RecordsAFallback_WithOnlyTheFallbackReadOnTheSpan()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await using OpenedFileStream opened = await OpenAgenticAsync(new LinkRefusedHandler(contentUrlAnswers: true), DownloadUrl);

        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                [AppsTelemetry.Tags.HttpResponseStatusCode] = 200,
                [AppsTelemetry.Tags.FilesDownloadLinkStatus] = 403,
            },
            TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(
            [
                new Dictionary<string, object?>
                {
                    [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Link,
                    [AppsTelemetry.Tags.HttpResponseStatusCode] = 403,
                    [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.Refused,
                },
                new Dictionary<string, object?>
                {
                    [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                    [AppsTelemetry.Tags.HttpResponseStatusCode] = 200,
                },
            ],
            requests.Measurements.Select(m => m.Tags));
    }

    /// <summary>When the fallback's token can't be acquired, that failure propagates as it is, and the span says the read was the fallback and gives the link's status.</summary>
    [Fact]
    public async Task PropagatesTheFallbacksCredentialFailure_Unchanged()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        int tokens = 0;
        GraphCredential secondFails = new(FileActor.AgenticUser, _ => ++tokens == 2 ? throw new InvalidOperationException("not-a-real-token-failure") : Task.FromResult<string?>("not-a-real-graph-token"));

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(() => new FileDownloader(new HttpClient(new LinkRefusedHandler(contentUrlAnswers: true))).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            DownloadUrl,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            secondFails,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            CancellationToken.None));

        Assert.DoesNotContain("sharing link was also tried", error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                [AppsTelemetry.Tags.FilesDownloadLinkStatus] = 403,
            },
            TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Single(requests.Measurements);
    }

    /// <summary>A fallback read that gets no response leaves the span with the fallback route, the link read's status and the reason, and no response status.</summary>
    [Fact]
    public async Task RecordsAFallbackThatGotNoResponse_WithoutTheLinkReadsStatus()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync<HttpRequestException>(() => OpenAgenticAsync(new LinkRefusedHandler(contentUrlAnswers: false), DownloadUrl));

        Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.Fallback,
                [AppsTelemetry.Tags.FilesDownloadLinkStatus] = 403,
                [AppsTelemetry.Tags.FilesDownloadErrorReason] = AppsTelemetry.FilesDownloadErrorReasons.Network,
            },
            TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Equal(2, requests.Measurements.Count);
    }

    /// <summary>A Graph read through the obsolete public overload records nothing, as before.</summary>
    [Fact]
    public async Task RecordsNothing_ForAPublicOverloadGraphRead()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await using OpenedFileStream opened = await new FileDownloader(new HttpClient(new RecordingHandler())).OpenFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            AgenticUserGraph,
            CancellationToken.None);

        Assert.Empty(capture.FilesDownload());
        Assert.Empty(requests.Measurements);
    }

    /// <summary>Answers every request with one status, a JSON error body and an optional <c>Retry-After</c>, or a body stream when one is given.</summary>
    private sealed class JsonErrorHandler(HttpStatusCode status, string body, string? retryAfter = null, Func<Stream>? bodyStream = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(status)
            {
                Content = bodyStream is null ? new StringContent(body, Encoding.UTF8, "application/json") : new StreamContent(bodyStream()),
                RequestMessage = request,
            };

            if (retryAfter is not null)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return Task.FromResult(response);
        }
    }

    /// <summary>A body stream that returns <c>text</c>, then cancels the caller's token as it reports the end of the body.</summary>
    private sealed class CancelAtEndStream(CancellationTokenSource cancel, string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, CancellationToken.None);
            if (read == 0)
            {
                await cancel.CancelAsync();
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>A caller who cancels just as a refused read's error body finishes reading gets the read counted with its status, and no reason.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task CountsTheRead_WithNoReason_WhenTheCallerCancelsAsTheErrorBodyFinishes(HttpStatusCode status)
    {
        using DownloadRequests requests = new();
        using CancellationTokenSource cancel = new();
        JsonErrorHandler handler = new(status, string.Empty, bodyStream: () => new CancelAtEndStream(cancel, """{"error":{"code":"itemNotFound","message":"no"}}"""));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAgenticAsync(handler, cancellationToken: cancel.Token));

        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.ContentUrl,
                [AppsTelemetry.Tags.HttpResponseStatusCode] = (int)status,
            },
            requests.SingleRequest());
    }

    /// <summary>A read answered through a final hop that left https was still sent, so it's counted with its status, and the error is unchanged.</summary>
    [Fact]
    public async Task CountsARead_AnsweredThroughAnHttpHop()
    {
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAgenticAsync(new HttpHopHandler()));

        Assert.Equal(
            new Dictionary<string, object?>
            {
                [AppsTelemetry.Tags.FilesDownloadRoute] = AppsTelemetry.FilesDownloadRoutes.ContentUrl,
                [AppsTelemetry.Tags.HttpResponseStatusCode] = 200,
            },
            requests.SingleRequest());
    }

    /// <summary>Answers with bytes from an <c>http</c> address, as a client without the redirect handler can.</summary>
    private sealed class HttpHopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("bytes"),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://contoso.sharepoint.com/download"),
            });
    }

    /// <summary>A caller who gives up while a credential that ignores the token is still acquiring one stops waiting, and nothing is sent or counted.</summary>
    [Fact]
    public async Task StopsWaitingForTheToken_WhenTheCallerCancels()
    {
        using DownloadRequests requests = new();
        using CancellationTokenSource cancel = new();
        TaskCompletionSource<string?> never = new();
        RecordingHandler handler = new();
        GraphCredential ignoresCancel = new(FileActor.AgenticUser, _ =>
        {
            cancel.Cancel();
            return never.Task;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            ignoresCancel,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(handler.Calls);
        Assert.Empty(requests.Measurements);
    }

    /// <summary>The obsolete public overload keeps waiting for a credential that ignores the caller's cancel, as before.</summary>
    [Fact]
    public async Task KeepsWaitingForTheToken_ForAPublicOverloadRead_WhenTheCallerCancels()
    {
        using CancellationTokenSource cancel = new();
        TaskCompletionSource<string?> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingHandler handler = new();
        GraphCredential ignoresCancel = new(FileActor.AgenticUser, _ =>
        {
            cancel.Cancel();
            return pending.Task;
        });

        Task<OpenedFileStream> read = new FileDownloader(new HttpClient(handler)).OpenFileStreamAsync(
            ConversationType.Personal,
            null,
            AgenticContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            ignoresCancel,
            cancel.Token);
        await Task.Delay(100);
        Assert.False(read.IsCompleted);

        pending.SetResult("not-a-real-graph-token");
        Exception? error = await Record.ExceptionAsync(async () => await (await read.WaitAsync(TimeSpan.FromSeconds(10))).DisposeAsync());

        Assert.Null(error);
        Assert.Single(handler.Calls);
    }

    /// <summary>The obsolete public overload keeps its behavior with a cancelled token: its credential is still asked for a token, and the request is still sent.</summary>
    [Fact]
    public async Task StillAcquiresTheToken_ForAPublicOverloadRead_WithACancelledToken()
    {
        using CancellationTokenSource cancel = new();
        await cancel.CancelAsync();
        int acquisitions = 0;
        GraphCredential counting = new(FileActor.AgenticUser, _ =>
        {
            acquisitions++;
            return Task.FromResult<string?>("not-a-real-graph-token");
        });
        RecordingHandler handler = new();

        Exception? error = await Record.ExceptionAsync(async () =>
        {
            await using OpenedFileStream opened = await new FileDownloader(new HttpClient(handler)).OpenFileStreamAsync(
                ConversationType.Personal,
                null,
                AgenticContentUrl,
                contentType: null,
                priorFetchSucceeded: false,
                counting,
                cancel.Token);
        });

        Assert.Null(error);
        Assert.Equal(1, acquisitions);
        Assert.Single(handler.Calls);
    }

    /// <summary>
    /// A token request that throws, as it does for a bot with no service principal in the file's tenant, is recorded with Entra's error code when its message has one.
    /// A pre-authorized URL is still sent, without a token, so only the token request's span is an error.
    /// </summary>
    [Theory]
    [InlineData("AADSTS7000229: The client application is missing service principal in the tenant.", "AADSTS7000229")]
    [InlineData("not-a-real-failure", null)]
    public async Task RecordsAFailedTokenRequest_WithEntrasErrorCode(string message, string? errorCode)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        SharePointCredential credential = new(
            (_, _, _) => Task.FromException<string?>(new InvalidOperationException(message)),
            conversationTenantId: null,
            () => Task.FromResult<string?>(Certificate));

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), credential, FileTenant, PreAuthorizedUrl);

        Activity outbound = Assert.Single(capture.AuthOutbound());
        Assert.Equal(OutboundTags(AppsTelemetry.AuthTenantSources.Attachment, AppsTelemetry.AuthTokenResults.Failed, errorCode), TagsOf(outbound));
        Assert.Equal(ActivityStatusCode.Error, outbound.Status);
        Activity download = Assert.Single(capture.FilesDownload());
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.NotSent, AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed, preAuthorized: true);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Unset, download.Status);
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>A token issued for a client secret isn't sent by design, so the token request is recorded as none rather than failed, and its span isn't an error.</summary>
    [Fact]
    public async Task RecordsAClientSecretsTokenAsNone_NotFailed()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        SharePointCredential credential = new(
            (_, _, _) => Task.FromException<string?>(new SharePointClientSecretTokenException()),
            conversationTenantId: null,
            () => Task.FromResult<string?>(Certificate));

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), credential, FileTenant, PreAuthorizedUrl);

        Activity outbound = Assert.Single(capture.AuthOutbound());
        Assert.Equal(OutboundTags(AppsTelemetry.AuthTenantSources.Attachment, AppsTelemetry.AuthTokenResults.None), TagsOf(outbound));
        Assert.Equal(ActivityStatusCode.Unset, outbound.Status);
        Assert.Empty(outbound.Events);
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.NotSent, AppsTelemetry.FilesDownloadNoTokenReasons.ClientSecretToken, preAuthorized: true);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task RecordsATokenRequestThatReturnedNone(string? token)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), CredentialOfKind(Certificate, token), FileTenant, PreAuthorizedUrl);

        Assert.Equal(OutboundTags(AppsTelemetry.AuthTenantSources.Attachment, AppsTelemetry.AuthTokenResults.None), TagsOf(Assert.Single(capture.AuthOutbound())));
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.NotSent, AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed, preAuthorized: true);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>
    /// Without a token, a download URL that isn't pre-authorized isn't sent. The download's span ends as an error, and the counter counts it once as stopped, with no status.
    /// Nothing recorded has the URL's path or the tenant.
    /// </summary>
    [Fact]
    public async Task RecordsAStoppedDownload_AsAFailure_ThatSentNoRequest()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        RecordingHandler handler = new();
        SharePointCredential credential = new(
            (_, _, _) => Task.FromException<string?>(new InvalidOperationException("AADSTS7000229: The client application is missing service principal in the tenant.")),
            conversationTenantId: null,
            () => Task.FromResult<string?>(Certificate));

        await Assert.ThrowsAsync<FileSharePointTokenException>(() => OpenAsync(handler, credential, FileTenant));

        Assert.Empty(handler.Calls);
        Activity download = Assert.Single(capture.FilesDownload());
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.NotSent,
            AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed,
            status: null,
            stopped: true);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Equal(typeof(FileSharePointTokenException).FullName, ExceptionTypeOf(download));
        Assert.Equal(expected, requests.SingleRequest());

        // Not the host, which the token span records in `auth.scope`.
        Assert.All(RecordedValues(capture, requests), value =>
        {
            Assert.DoesNotContain(DownloadUrl.AbsolutePath, value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(FileTenant, value, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// When the token cache returns a token issued for the bot's client secret, the token provider requests one again with the SharePoint credential.
    /// The download's <c>auth.outbound</c> span says so.
    /// </summary>
    [Fact]
    public async Task TagsTheTokenRequest_WhenTheTokenProviderDropsACachedTokenIssuedForASecret()
    {
        string secretIssued = UnsignedJwt("{\"aud\":\"00000003-0000-0ff1-ce00-000000000000\",\"appidacr\":\"1\"}");
        string certificateIssued = UnsignedJwt("{\"aud\":\"00000003-0000-0ff1-ce00-000000000000\",\"appidacr\":\"2\"}");
        Mock<IAuthorizationHeaderProvider> header = new();
        header
            .SetupSequence(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Bearer " + secretIssued)
            .ReturnsAsync("Bearer " + certificateIssued);
        BotTokenProvider provider = new(header.Object, "AzureAd") { ApplicationOptions = new CertificateOptions() };
        SharePointCredential credential = new(
            (scope, tenantId, ct) => provider.GetSharePointTokenForDownloadAsync(scope, tenantId, ct),
            conversationTenantId: null,
            provider.GetSharePointCredentialKindAsync);
        using SpanCapture capture = new();
        RecordingHandler handler = new();

        await using OpenedFileStream opened = await OpenAsync(handler, credential, FileTenant);

        Assert.Equal("Bearer " + certificateIssued, Assert.Single(handler.Calls).Authorization);
        Activity outbound = Assert.Single(capture.AuthOutbound());
        Dictionary<string, object?> expected = OutboundTags(AppsTelemetry.AuthTenantSources.Attachment, AppsTelemetry.AuthTokenResults.Acquired);
        expected[Telemetry.Tags.AuthTokenCachedSecretDropped] = true;
        Assert.Equal(expected, TagsOf(outbound));
    }

    /// <summary>The download URL's expiry can't be read, so a <c>401</c> or <c>403</c> records it as unknown and isn't reported as expired.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(FileAccessException), AppsTelemetry.FilesDownloadErrorReasons.Refused, AppsTelemetry.FilesDownloadUrlExpiry.Unknown)]
    [InlineData(HttpStatusCode.Forbidden, typeof(FileAccessException), AppsTelemetry.FilesDownloadErrorReasons.Refused, AppsTelemetry.FilesDownloadUrlExpiry.Unknown)]
    [InlineData(HttpStatusCode.NotFound, typeof(FileDownloadException), AppsTelemetry.FilesDownloadErrorReasons.NotFound, null)]
    [InlineData(HttpStatusCode.InternalServerError, typeof(FileDownloadException), AppsTelemetry.FilesDownloadErrorReasons.Failed, null)]
    public async Task RecordsTheResponseStatus_AndTheErrorItRaises(HttpStatusCode status, Type error, string errorReason, string? urlExpired)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync(error, () => OpenAsync(new RecordingHandler(status), CredentialOfKind(Certificate), FileTenant));

        Activity download = Assert.Single(capture.FilesDownload());
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, status: (int)status, errorReason: errorReason, urlExpired: urlExpired);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Equal(error.FullName, ExceptionTypeOf(download));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task RecordsTheRequest_WhenItGetsNoResponse()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync<HttpRequestException>(() => OpenAsync(new UnansweredHandler(), CredentialOfKind(Certificate), FileTenant));

        Activity download = Assert.Single(capture.FilesDownload());
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, status: null, errorReason: AppsTelemetry.FilesDownloadErrorReasons.Network);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Equal(typeof(HttpRequestException).FullName, ExceptionTypeOf(download));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>A request that times out is cancelled by the client, not the caller, so it's recorded as a network failure.</summary>
    [Fact]
    public async Task RecordsATimeoutTheCallerDidNotAskFor_AsANetworkFailure()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await Assert.ThrowsAsync<TaskCanceledException>(() => OpenAsync(new UnansweredHandler(new TaskCanceledException("not-a-real-timeout")), CredentialOfKind(Certificate), FileTenant));

        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, status: null, errorReason: AppsTelemetry.FilesDownloadErrorReasons.Network);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    [Fact]
    public async Task RecordsADownloadTheCallerCancelled_AsCancelled_AndMarksItsSpanAnError()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        using CancellationTokenSource cancellation = new();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OpenAsync(new CancellingHandler(cancellation), CredentialOfKind(Certificate), FileTenant, cancellationToken: cancellation.Token));

        Activity download = Assert.Single(capture.FilesDownload());
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, status: null, errorReason: AppsTelemetry.FilesDownloadErrorReasons.Cancelled);
        Assert.Equal(expected, TagsOf(download));
        Assert.Equal(ActivityStatusCode.Error, download.Status);
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>A credential built with the public constructor doesn't say what kind it is, so neither span nor the counter names one.</summary>
    [Fact]
    public async Task LeavesTheKindOut_WhenTheCredentialDoesNotSayWhatItIs()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), Credential(), FileTenant);

        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.Sent, kind: null);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Null(Assert.Single(capture.AuthOutbound()).GetTagItem(AppsTelemetry.Tags.AuthCredentialKind));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>Only whether the URL is pre-authorized is recorded. Never the URL, the token or the tenant, on a download that works or one SharePoint refuses.</summary>
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task RecordsWhetherTheUrlIsPreAuthorized_ButNeverTheUrl_TheTokenOrTheTenant(HttpStatusCode status)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        SharePointCredential credential = CredentialOfKind(Certificate, NotARealToken);

        if (status == HttpStatusCode.OK)
        {
            await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(status), credential, FileTenant, PreAuthorizedUrl);
        }
        else
        {
            await Assert.ThrowsAsync<FileAccessException>(() => OpenAsync(new RecordingHandler(status), credential, FileTenant, PreAuthorizedUrl));
        }

        // This pre-authorized URL's grant can't be decoded, so its 401 records the expiry as unknown and isn't reported as expired.
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.Sent,
            preAuthorized: true,
            status: (int)status,
            errorReason: status == HttpStatusCode.OK ? null : AppsTelemetry.FilesDownloadErrorReasons.Refused,
            urlExpired: status == HttpStatusCode.OK ? null : AppsTelemetry.FilesDownloadUrlExpiry.Unknown);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());

        string[] recorded = RecordedValues(capture, requests);
        Assert.NotEmpty(recorded);
        Assert.All(recorded, value =>
        {
            Assert.DoesNotContain(NotARealToken, value, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-real-url-credential", value, StringComparison.Ordinal);
            Assert.DoesNotContain(PreAuthorizedUrl.AbsolutePath, value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(FileTenant, value, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("https://contoso.sharepoint.com/download.aspx?UniqueId=1&tempauth=x", true)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?TempAuth=x&UniqueId=1", true)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?tempauth", true)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?temp%61uth=x", true)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?UniqueId=1", false)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?tempauthx=1", false)]
    [InlineData("https://contoso.sharepoint.com/download.aspx?UniqueId=tempauth", false)]
    [InlineData("https://contoso.sharepoint.com/tempauth/download.aspx", false)]
    [InlineData("https://contoso.sharepoint.com/download.aspx#tempauth=x", false)]
    [InlineData("https://contoso.sharepoint.com/download.aspx??tempauth=x", false)]
    public void IsPreAuthorizedUrl_ReadsOnlyTheNamesInTheQuery(string url, bool preAuthorized)
        => Assert.Equal(preAuthorized, FileDownloader.IsPreAuthorizedUrl(new Uri(url)));

    /// <summary>Each message is an exception's, outermost first.</summary>
    [Theory]
    [InlineData(new[] { "AADSTS700016: Application with identifier 'x' was not found in the directory 'y'. AADSTS90002 follows." }, "AADSTS700016")]
    [InlineData(new[] { "outer", "AADSTS7000229: The client application is missing service principal in the tenant." }, "AADSTS7000229")]
    [InlineData(new[] { "0", "1", "2", "3", "AADSTS50000 in the fifth exception" }, "AADSTS50000")]
    [InlineData(new[] { "0", "1", "2", "3", "4", "AADSTS50000 in the sixth exception" }, null)]
    [InlineData(new[] { "XAADSTS700016, AADSTS and AADSTS700016X are not codes" }, null)]
    public void EntraErrorCodeOf_ReadsTheFirstCode_InTheExceptionOrItsFirstFourInnerExceptions(string[] messages, string? code)
    {
        Exception? exception = null;

        for (int i = messages.Length - 1; i >= 0; i--)
        {
            exception = new InvalidOperationException(messages[i], exception);
        }

        Assert.Equal(code, AppsTelemetry.EntraErrorCodeOf(exception));
        Assert.Null(AppsTelemetry.EntraErrorCodeOf(null));
    }

    /// <summary>A credential that also says what kind it is, as the SDK builds it.</summary>
    private static SharePointCredential CredentialOfKind(string kind, string? token = SpToken, string? conversationTenantId = null, List<(string Scope, string TenantId)>? calls = null)
        => new(
            (scope, tenantId, _) =>
            {
                calls?.Add((scope, tenantId));
                return Task.FromResult(token);
            },
            conversationTenantId,
            () => Task.FromResult<string?>(kind));

    /// <summary>The tags a download's <c>files.download</c> span and its <c>teams.files.download.requests</c> measurement have. The span's <c>files.download.error_code</c>, which the counter never gets, isn't one of them.</summary>
    private static Dictionary<string, object?> DownloadTags(
        string token,
        string? noTokenReason = null,
        string? kind = Certificate,
        bool preAuthorized = false,
        int? status = 200,
        bool stopped = false,
        string? errorReason = null,
        string? urlExpired = null)
    {
        Dictionary<string, object?> tags = new()
        {
            [AppsTelemetry.Tags.FilesDownloadToken] = token,
            [AppsTelemetry.Tags.FilesDownloadUrlPreAuthorized] = preAuthorized,
            [AppsTelemetry.Tags.FilesDownloadStopped] = stopped,
        };

        if (noTokenReason is not null)
        {
            tags[AppsTelemetry.Tags.FilesDownloadNoTokenReason] = noTokenReason;
        }

        if (kind is not null)
        {
            tags[AppsTelemetry.Tags.AuthCredentialKind] = kind;
        }

        if (status is not null)
        {
            tags[AppsTelemetry.Tags.HttpResponseStatusCode] = status.Value;
        }

        if (urlExpired is not null)
        {
            tags[AppsTelemetry.Tags.FilesDownloadUrlExpired] = urlExpired;
        }

        if (errorReason is not null)
        {
            tags[AppsTelemetry.Tags.FilesDownloadErrorReason] = errorReason;
        }

        return tags;
    }

    /// <summary>The tags the <c>auth.outbound</c> span of a download's token request has, for a certificate.</summary>
    private static Dictionary<string, object?> OutboundTags(string tenantSource, string result, string? errorCode = null)
    {
        Dictionary<string, object?> tags = new()
        {
            [AppsTelemetry.Tags.AuthFlow] = AppsTelemetry.AuthFlows.AppOnly,
            [AppsTelemetry.Tags.AuthCredentialUse] = AppsTelemetry.AuthCredentialUses.SharePoint,
            [AppsTelemetry.Tags.AuthScope] = Scope,
            [AppsTelemetry.Tags.AuthTenantSource] = tenantSource,
            [AppsTelemetry.Tags.AuthCredentialKind] = Certificate,
            [AppsTelemetry.Tags.AuthTokenResult] = result,
        };

        if (errorCode is not null)
        {
            tags[AppsTelemetry.Tags.AuthErrorCode] = errorCode;
        }

        return tags;
    }

    private static Dictionary<string, object?> TagsOf(Activity span) => span.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value);

    /// <summary>Every tag value on the captured spans, their events and the counter's measurements, as text.</summary>
    private static string[] RecordedValues(SpanCapture capture, DownloadRequests requests) =>
    [
        .. capture.Stopped
            .SelectMany(span => span.TagObjects.Concat(span.Events.SelectMany(e => e.Tags)))
            .Concat(requests.Measurements.SelectMany(m => m.Tags))
            .Select(tag => Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty),
    ];

    private static object? ExceptionTypeOf(Activity span)
        => Assert.Single(span.Events, e => e.Name == "exception").Tags.Single(tag => tag.Key == "exception.type").Value;

    private static string UnsignedJwt(string claimsJson) => Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64Url(claimsJson) + ".";

    private static string Base64Url(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Fails every request before a response arrives, as an unreachable host does.</summary>
    private sealed class UnansweredHandler(Exception? failure = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(failure ?? new HttpRequestException("not-a-real-connection-failure"));
    }

    /// <summary>Cancels the caller's token once the request is sent, then waits for the cancellation.</summary>
    private sealed class CancellingHandler(CancellationTokenSource caller) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await caller.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>Records each measurement of <c>teams.files.download.requests</c>, with its tags.</summary>
    private sealed class DownloadRequests : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(long Value, Dictionary<string, object?> Tags)> _measurements = [];

        public DownloadRequests()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == TeamsBotApplicationTelemetry.MeterName && instrument.Name == AppsTelemetry.Metrics.FilesDownloadRequests)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                Dictionary<string, object?> copy = [];

                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    copy[tag.Key] = tag.Value;
                }

                lock (_measurements)
                {
                    _measurements.Add((value, copy));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, Dictionary<string, object?> Tags)> Measurements
        {
            get
            {
                lock (_measurements)
                {
                    return [.. _measurements];
                }
            }
        }

        /// <summary>The tags of the only measurement, after checking it counted one request.</summary>
        public Dictionary<string, object?> SingleRequest()
        {
            (long value, Dictionary<string, object?> tags) = Assert.Single(Measurements);
            Assert.Equal(1, value);
            return tags;
        }

        public void Dispose() => _listener.Dispose();
    }
}
