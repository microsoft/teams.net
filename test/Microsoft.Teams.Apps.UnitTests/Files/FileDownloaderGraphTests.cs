// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// The Graph <c>/shares</c> fetch route used on an agentic user's turn, the <c>downloadUrl</c> route used on any other turn, and what happens when a pre-authorized URL expires.
/// </summary>
public class FileDownloaderGraphTests
{
    private static readonly Uri ContentUrl = new("https://contoso.sharepoint.com/personal/a/Documents/report.pdf");

    // A pre-authorized URL, so a bot turn with no SharePoint credential still sends it.
    private static readonly Uri DownloadUrl = new("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1&tempauth=" + PreAuthorizedGrants.Expired);

    /// <summary>Records every request the dispatcher makes, so the number of requests a route makes is observable rather than inferred.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly IReadOnlyList<(HttpStatusCode Status, string? Body)> _responses;
        private int _index;

        public RecordingHandler(params (HttpStatusCode Status, string? Body)[] responses) => _responses = responses;

        public List<(Uri? Url, string? Authorization)> Calls { get; } = [];

        /// <summary>The <c>Prefer</c> values each request carried, as sent.</summary>
        public List<string[]> Prefers { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri, request.Headers.Authorization?.ToString()));
            Prefers.Add(request.Headers.TryGetValues("Prefer", out IEnumerable<string>? prefer) ? [.. prefer] : []);

            (HttpStatusCode status, string? body) = _responses[Math.Min(_index++, _responses.Count - 1)];
            HttpResponseMessage response = new(status);

            if (status == HttpStatusCode.OK)
            {
                response.Content = new StringContent(body ?? "bytes", Encoding.UTF8, "application/pdf");
            }
            else if (body is not null)
            {
                response.Content = new StringContent(body);
            }

            return Task.FromResult(response);
        }
    }

    private static FileDownloader DownloaderFor(RecordingHandler handler) => new(new HttpClient(handler));

    private static GraphCredential Credential(FileActor actor, string? token, Uri? baseUrlRoot = null)
        => new(actor, _ => Task.FromResult(token), baseUrlRoot);

    private static readonly Func<RecordingHandler, GraphCredential> App = _ => Credential(FileActor.App, "app-token");

    // Passes the CouldReachDriveItems allowlist on its Sites. prefix, yet grants nothing until an admin grants specific sites.
    // The token names the permission, not the sites, so the gate cannot tell the two apart.
    private static readonly Func<RecordingHandler, GraphCredential> SitesSelected =
        _ => Credential(FileActor.App, Jwt(new { roles = new[] { "Sites.Selected" } }));
    private static readonly Func<RecordingHandler, GraphCredential> Agentic = _ => Credential(FileActor.AgenticUser, "agent-token");

    /// <summary>A JWT whose payload carries the given claims. Only the payload segment is ever read.</summary>
    private static string Jwt(object claims)
        => $"{Segment("{\"alg\":\"RS256\"}")}.{Segment(JsonSerializer.Serialize(claims))}.sig";

    private static string Segment(string json)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('/', '_').Replace('+', '-');

    private static Task<OpenedFileStream> OpenAsync(
        FileDownloader downloader,
        Uri? downloadUrl,
        Uri? contentUrl,
        GraphCredential? credential,
        bool priorFetchSucceeded = false,
        ConversationType? scope = null)
        => downloader.OpenIncomingFileStreamAsync(
            scope ?? ConversationType.Personal,
            downloadUrl,
            contentUrl,
            contentType: null,
            priorFetchSucceeded,
            credential,
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            CancellationToken.None);

    private static Task<OpenedFileStream> OpenPublicAsync(
        FileDownloader downloader,
        Uri? downloadUrl,
        Uri? contentUrl,
        GraphCredential? credential,
        ConversationType? scope = null)
        => downloader.OpenFileStreamAsync(
            scope ?? ConversationType.Personal,
            downloadUrl,
            contentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential,
            CancellationToken.None);

    // ==================== the Graph fetch route ====================

    [Fact]
    public async Task ResolvesBytesThroughShares_OnAnAgenticUsersTurn()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler));

        (Uri? url, _) = Assert.Single(handler.Calls);
        Assert.Contains($"/shares/{GraphShare.EncodeSharingUrl(ContentUrl.OriginalString)}/driveItem/content", url!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("application/pdf; charset=utf-8", opened.ContentType);
    }

    [Fact]
    public async Task AddressesTheSovereignHost_WithTheApiVersion_WhenTheCredentialCarriesOne()
    {
        // The configured value is a host root and the version is appended here rather than by a Graph client, so a mismatch produces a 404 that reads like a missing item.
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        GraphCredential sovereign = Credential(FileActor.AgenticUser, "agent-token", new Uri("https://graph.microsoft.us"));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, sovereign);

        Assert.StartsWith("https://graph.microsoft.us/v1.0/shares/", handler.Calls[0].Url!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeverSendsTheGraphToken_ToTheDownloadUrl_EvenWhenACredentialIsAvailable()
    {
        // This URL points at file storage, so the Graph token must not ride along.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, App(handler));

        Assert.Equal(DownloadUrl, handler.Calls[0].Url);
        Assert.Null(handler.Calls[0].Authorization);
    }

    [Fact]
    public async Task UsesTheAgenticCredential_WhenOneIsSupplied()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler));

        Assert.Equal("Bearer agent-token", handler.Calls[0].Authorization);
    }

    [Fact]
    public async Task ReportsNoGraphCredential_BeforeMakingAnyRequest_WhenTheTokenResolvesEmpty()
    {
        // The agentic user has no consented Graph permissions. Detectable without a round trip, so this surfaces as a named failure rather than an opaque Graph 401.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, null)));
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Empty(handler.Calls);
    }

    /// <summary>
    /// When acquiring the agentic user's token throws, the error says the token could not be acquired and carries the cause, rather than the permissions guidance meant for a token without file permissions.
    /// An empty cause leaves no empty parentheses.
    /// </summary>
    [Theory]
    [InlineData("AADSTS82022: The service principal was not found in the tenant.", "cannot fetch file bytes through Graph: the agentic user's token could not be acquired (AADSTS82022: The service principal was not found in the tenant.)")]
    [InlineData("", "cannot fetch file bytes through Graph: the agentic user's token could not be acquired")]
    public async Task SaysTheTokenCouldNotBeAcquired_WhenTheAgenticUsersCredentialThrows(string cause, string expected)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        GraphCredential throwing = new(FileActor.AgenticUser, _ => throw new InvalidOperationException(cause), null);

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, throwing));

        Assert.Equal(expected, error.Message);
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Equal(cause, error.Cause);
        Assert.Empty(handler.Calls);
    }

    /// <summary>An app credential's acquisition failure, reachable only through the obsolete public overloads, keeps its existing message.</summary>
    [Fact]
    public async Task KeepsTheExistingMessage_WhenAnAppCredentialThrows()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        GraphCredential throwing = new(FileActor.App, _ => throw new InvalidOperationException("AADSTS7000215: Invalid client secret provided."), null);

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, throwing));

        Assert.Equal($"cannot fetch file bytes through Graph: {FileCredentialException.NoCredentialGuidance(FileActor.App)} (AADSTS7000215: Invalid client secret provided.)", error.Message);
        Assert.Equal("AADSTS7000215: Invalid client secret provided.", error.Cause);
    }

    /// <summary>An unexpected activity is still reported as one, ahead of the token-acquisition message.</summary>
    [Fact]
    public async Task ReportsAnUnexpectedActivity_AheadOfTheTokenAcquisitionMessage()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        GraphCredential unexpected = new(FileActor.AgenticUser, _ => throw new UnexpectedActivityException("agentic user recipient has no agentic app ID"), null);

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, unexpected));

        Assert.StartsWith("cannot fetch file bytes through Graph: unexpected activity:", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be acquired", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsNoGraphCredential_ForATokenCarryingNoRolesAndNoScopes_BeforeAnyRequest()
    {
        // Verified against real Graph 2026-08-26: a token with an empty `roles` claim returns 401 generalException/spException, which is indistinguishable on the wire from a genuine denial but has a completely different fix.
        // Calling it accessDenied sends the developer to check file sharing when the real problem is that the identity has no Graph permissions at all.
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        string roleless = Jwt(new { aud = "https://graph.microsoft.com", roles = Array.Empty<string>() });

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, roleless)));
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ReportsNoGraphCredential_WhenEveryScopeIsNonFile_BeforeAnyRequest()
    {
        // The case `.default` creates and an emptiness check misses.
        // A blueprint consented to unrelated Graph permissions returns a POPULATED scp with nothing file-capable in it, so "carries any permission at all" passes and the developer gets a late 403 indistinguishable from "not shared with you".
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        string unrelated = Jwt(new { scp = "profile openid email Mail.Send Chat.ReadWrite User.Read.All" });

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, unrelated)));
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Contains("no usable Graph permissions", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be acquired", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Proceeds_WhenADelegatedTokenCarriesAFileCapableScope()
    {
        // The shape the live blueprint actually issues, measured 2026-09-09: `.default` returned eleven scopes, of which only Files.ReadWrite.All and Sites.Read.All are file-capable.
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        string capable = Jwt(new { scp = "profile openid email Mail.Send Files.ReadWrite.All Sites.Read.All" });

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, capable));

        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Proceeds_WhenTheTokenCarriesApplicationRoles()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        string token = Jwt(new { roles = new[] { "Files.Read.All" } });

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, token));

        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Proceeds_WhenTheTokenCarriesDelegatedScopes_AsAnAgenticUserTokenDoes()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        string token = Jwt(new { scp = "profile openid Files.Read.All" });

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, token));

        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task FailsOpen_OnATokenThatIsNotADecodableJwt()
    {
        // An unexpected token shape must not block a fetch that might have worked.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, "not-a-jwt"));

        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Maps403_ToAccessDenied_NamingTheActor()
    {
        RecordingHandler handler = new((HttpStatusCode.Forbidden, null));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler)));
        Assert.Equal(403, error.Status);
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Contains("the agentic user", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Answers every request with one status, body and optional <c>Retry-After</c>.</summary>
    private sealed class StatusHandler(HttpStatusCode status, string? body, string? retryAfter = null, Func<Stream>? bodyStream = null, string mediaType = "application/json") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(status)
            {
                Content = bodyStream is not null ? new StreamContent(bodyStream()) : new StringContent(body ?? string.Empty, Encoding.UTF8, mediaType),
                RequestMessage = request,
            };

            if (retryAfter is not null)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return Task.FromResult(response);
        }
    }

    private const string GraphErrorBody = """{"error":{"code":"itemNotFound","message":"The resource could not be found."}}""";

    /// <summary>
    /// An agentic user's Graph read that fails with a status other than 401 or 403 throws the same typed error as the bot's download URL read, with Graph's text as <see cref="FileDownloadException.Details"/> and in the message.
    /// It is still an <see cref="HttpRequestException"/>, so existing catches keep working.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound, null, FileDownloadReason.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, null, FileDownloadReason.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "30", FileDownloadReason.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, FileDownloadReason.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, null, FileDownloadReason.Failed)]
    [InlineData(HttpStatusCode.BadRequest, null, FileDownloadReason.Failed)]
    [InlineData(HttpStatusCode.Conflict, null, FileDownloadReason.Failed)]
    [InlineData(HttpStatusCode.Gone, null, FileDownloadReason.Failed)]
    public async Task ThrowsFileDownloadException_WithGraphsText_OnAnAgenticUsersGraphRead(HttpStatusCode status, string? retryAfter, FileDownloadReason reason)
    {
        FileDownloader downloader = new(new HttpClient(new StatusHandler(status, GraphErrorBody, retryAfter)));

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(downloader, null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal(reason, error.Reason);
        Assert.Equal((int)status, error.Status);
        Assert.Equal("itemNotFound", error.ErrorCode);
        Assert.Equal(retryAfter, error.RetryAfter);
        Assert.Equal("itemNotFound: The resource could not be found.", error.Details);
        Assert.EndsWith(" (service said: itemNotFound: The resource could not be found.)", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A Graph 401 or 403 carries the service's error code from a JSON body, and none from any other body.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "application/json", "itemNotFound")]
    [InlineData(HttpStatusCode.Unauthorized, "application/json", "itemNotFound")]
    [InlineData(HttpStatusCode.Forbidden, "text/plain", null)]
    public async Task CarriesTheErrorCode_OnARefusedGraphRead(HttpStatusCode status, string mediaType, string? errorCode)
    {
        string body = mediaType == "application/json" ? GraphErrorBody : "denied";
        FileDownloader downloader = new(new HttpClient(new StatusHandler(status, body, mediaType: mediaType)));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(downloader, null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal((int)status, error.Status);
        Assert.Equal(errorCode, error.ErrorCode);
    }

    /// <summary>A caller who cancels just as a refused read's error body finishes reading gets the cancellation, not an access error.</summary>
    [Fact]
    public async Task SurfacesTheCallersCancel_WhenItLandsAsARefusedReadsBodyFinishes()
    {
        using CancellationTokenSource cancel = new();
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.Forbidden, null, bodyStream: () => new CancelAtEndStream(cancel, GraphErrorBody))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            Credential(FileActor.AgenticUser, "agent-token"),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));
    }

    /// <summary>A body that isn't a Graph error envelope is kept as text, with no error code.</summary>
    [Fact]
    public async Task KeepsANonJsonBodyAsDetails_WithNoErrorCode_OnAnAgenticUsersGraphRead()
    {
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.BadGateway, "upstream unavailable", mediaType: "text/plain")));

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(downloader, null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Null(error.ErrorCode);
        Assert.Equal("upstream unavailable", error.Details);
        Assert.Contains("(service said: upstream unavailable)", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A bot's download URL read keeps its message free of the response body and has no <see cref="FileDownloadException.Details"/>.</summary>
    [Fact]
    public async Task KeepsTheBodyOutOfABotsDownloadUrlError()
    {
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.NotFound, GraphErrorBody)));

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(downloader, DownloadUrl, ContentUrl, null));

        // The body was read for its code, so its text was available to the bot path.
        Assert.Equal("itemNotFound", error.ErrorCode);
        Assert.Null(error.Details);
        Assert.DoesNotContain("could not be found", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("service said", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A caller who cancels while the error body is being read gets the cancellation, not a download error.</summary>
    [Fact]
    public async Task SurfacesTheCallersCancel_NotADownloadError_WhileTheErrorBodyIsRead()
    {
        using CancellationTokenSource cancel = new();
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.NotFound, null, bodyStream: () => new CancelOnReadStream(cancel))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            Credential(FileActor.AgenticUser, "agent-token"),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));
    }

    /// <summary>A caller who cancels just as the error body finishes reading gets the cancellation, not a download error.</summary>
    [Fact]
    public async Task SurfacesTheCallersCancel_WhenItLandsAsTheErrorBodyFinishes()
    {
        using CancellationTokenSource cancel = new();
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.NotFound, null, bodyStream: () => new CancelAtEndStream(cancel, GraphErrorBody))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            null,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            Credential(FileActor.AgenticUser, "agent-token"),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));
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

    /// <summary>A body stream that cancels the caller's token on its first read, then waits until that cancellation is observed.</summary>
    private sealed class CancelOnReadStream(CancellationTokenSource cancel) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // ==================== the sharing link read ====================

    private static readonly Uri SharingLink = new("https://contoso.sharepoint.com/:w:/s/abc");

    /// <summary>Answers each request by its host and records what was sent, behind the shipped redirect handler.</summary>
    private sealed class HostScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Url, string? Authorization)> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            HttpResponseMessage response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static FileDownloader FollowingRedirects(HostScriptedHandler inner) => new(new HttpClient(new FileRedirectHandler { InnerHandler = inner }));

    private static HttpResponseMessage RedirectTo(string location) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private static HttpResponseMessage Bytes() => new(HttpStatusCode.OK) { Content = new StringContent("bytes") };

    private static HttpResponseMessage Unauthorized() => new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"code":"unauthenticated","message":"Pre-authenticated URLs are disabled."}}""") };

    private const string RedirectRefused = "cannot fetch file bytes through Graph: the redirect to SharePoint was refused for the agentic user. The tenant may have turned off pre-authenticated download URLs (service said: unauthenticated: Pre-authenticated URLs are disabled.)";

    /// <summary>
    /// Both ways Graph answers a read, on the sharing link read and on a <c>contentUrl</c> read: a redirect to SharePoint, followed without <c>Authorization</c>, or a Graph read answered without a redirect.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ReadsTheBytes_WhetherGraphRedirectsOrNot(bool linkRead, bool redirects)
    {
        HostScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com" && redirects
            ? RedirectTo("https://contoso.sharepoint.com/_layouts/15/download.aspx?UniqueId=1&tempauth=hop")
            : Bytes());

        await using OpenedFileStream opened = await OpenAsync(FollowingRedirects(inner), linkRead ? SharingLink : null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token"));

        Assert.Equal(redirects ? 2 : 1, inner.Sent.Count);
        Assert.Equal(GraphShare.BuildDriveItemContentUrl(linkRead ? SharingLink : ContentUrl), inner.Sent[0].Url);
        Assert.Contains("agent-token", inner.Sent[0].Authorization, StringComparison.Ordinal);
        if (redirects)
        {
            Assert.Equal("contoso.sharepoint.com", inner.Sent[1].Url.Host);
            Assert.Null(inner.Sent[1].Authorization);
        }
    }

    /// <summary>A sharing link read reports the Graph address with the encoded link replaced by <c>u!redacted</c>, under the credential's Graph root; a <c>contentUrl</c> read reports its real address.</summary>
    [Fact]
    public async Task RedactsTheLinkInTheSourceUrl_UnderACustomGraphRoot()
    {
        Uri root = new("https://graph.microsoft.us");
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream link = await OpenAsync(DownloaderFor(handler), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token", root));
        await using OpenedFileStream content = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token", root));

        Assert.Equal(GraphShare.BuildDriveItemContentUrl(SharingLink, root), handler.Calls[0].Url);
        Assert.Equal("https://graph.microsoft.us/v1.0/shares/u!redacted/driveItem/content", link.SourceUrl.OriginalString);
        Assert.Equal(GraphShare.BuildDriveItemContentUrl(ContentUrl, root), content.SourceUrl);
    }

    /// <summary>A 401 from the host Graph redirected to says the redirect was refused; the status, identity and the service's own text are kept.</summary>
    [Theory]
    [InlineData("https://contoso.sharepoint.com/download")]
    [InlineData("https://graph.microsoft.com:8443/download")]
    public async Task SaysTheRedirectWasRefused_OnA401FromAnotherHost(string redirectTo)
    {
        HostScriptedHandler inner = new(r => r.RequestUri!.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal) ? RedirectTo(redirectTo) : Unauthorized());

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal(RedirectRefused, error.Message);
        Assert.Equal(401, error.Status);
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Equal("unauthenticated: Pre-authenticated URLs are disabled.", error.Details);
        Assert.Equal("unauthenticated", error.ErrorCode);
    }

    /// <summary>A <c>contentUrl</c> read refused by the host Graph redirected to says so too.</summary>
    [Fact]
    public async Task SaysTheRedirectWasRefused_OnAContentUrlRead()
    {
        HostScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com" ? RedirectTo("https://contoso.sharepoint.com/download") : Unauthorized());

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), null, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal(RedirectRefused, error.Message);
    }

    /// <summary>A 403 from the host Graph redirected to keeps the access guidance: only a 401 there means the redirect was refused.</summary>
    [Fact]
    public async Task KeepsTheAccessGuidance_OnA403FromAnotherHost()
    {
        HostScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com"
            ? RedirectTo("https://contoso.sharepoint.com/download")
            : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"accessDenied","message":"Access denied."}}""") });

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.DoesNotContain("redirect to SharePoint was refused", error.Message, StringComparison.Ordinal);
        Assert.Equal(403, error.Status);
        Assert.Equal("accessDenied", error.ErrorCode);
    }

    /// <summary>A refused sharing link read's message holds neither the link nor its encoded form.</summary>
    [Fact]
    public async Task KeepsTheLinkOutOfARefusedLinkReadsMessage()
    {
        FileDownloader downloader = new(new HttpClient(new StatusHandler(HttpStatusCode.Forbidden, GraphErrorBody)));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(downloader, SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.DoesNotContain(SharingLink.OriginalString, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(GraphShare.EncodeSharingUrl(SharingLink.OriginalString), error.Message, StringComparison.Ordinal);
    }

    /// <summary>An app credential's read through the obsolete public overload, redirected to another host and refused, keeps the access guidance, since the refused-redirect wording names the agentic user.</summary>
    [Fact]
    public async Task KeepsTheAccessGuidance_ForAnAppCredentialsRefusedRedirect()
    {
        HostScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com" ? RedirectTo("https://contoso.sharepoint.com/download") : Unauthorized());

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenPublicAsync(FollowingRedirects(inner), null, ContentUrl, Credential(FileActor.App, "app-token")));

        Assert.DoesNotContain("redirect to SharePoint was refused", error.Message, StringComparison.Ordinal);
        Assert.Equal(401, error.Status);
        Assert.Equal(FileActor.App, error.Actor);
    }

    /// <summary>A 401 from Graph itself, or after a redirect that stays on Graph's host and port, keeps the access guidance.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsTheAccessGuidance_OnA401FromGraphsOwnHost(bool redirectsOnGraph)
    {
        HostScriptedHandler inner = new(r => redirectsOnGraph && r.RequestUri!.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal)
            ? RedirectTo("https://graph.microsoft.com/elsewhere")
            : Unauthorized());

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.DoesNotContain("redirect to SharePoint was refused", error.Message, StringComparison.Ordinal);
        Assert.Equal(401, error.Status);
    }

    // ==================== falling back to contentUrl after a failed link read ====================

    private static readonly Uri LinkRead = GraphShare.BuildDriveItemContentUrl(SharingLink);

    private static readonly Uri ContentUrlRead = GraphShare.BuildDriveItemContentUrl(ContentUrl);

    /// <summary>Records each warning, so a test can check the fallback logs one and what it says.</summary>
    private sealed class WarningLogger : Microsoft.Extensions.Logging.ILogger<FileDownloader>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static HttpResponseMessage GraphError(HttpStatusCode status, string code)
        => new(status) { Content = new StringContent("{\"error\":{\"code\":\"" + code + "\",\"message\":\"Graph said no.\"}}", Encoding.UTF8, "application/json") };

    /// <summary>Answers the link read with <paramref name="link"/> and the <c>contentUrl</c> read with <paramref name="contentUrl"/>.</summary>
    private static HostScriptedHandler Routed(Func<HttpResponseMessage> link, Func<HttpResponseMessage> contentUrl)
        => new(r => r.RequestUri == LinkRead ? link() : contentUrl());

    /// <summary>
    /// A link read that gets a 400, 403 or 404 logs one warning, holding no address, and reads the <c>contentUrl</c> once.
    /// The bytes come back with the <c>contentUrl</c> read's real address, as for a card without a link, such as a bot's file card that names no tenant.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalidRequest")]
    [InlineData(HttpStatusCode.Forbidden, "accessDenied")]
    [InlineData(HttpStatusCode.NotFound, "itemNotFound")]
    public async Task FallsBackToTheContentUrl_WhenTheLinkReadFails(HttpStatusCode linkStatus, string code)
    {
        HostScriptedHandler inner = Routed(() => GraphError(linkStatus, code), Bytes);
        WarningLogger logger = new();

        await using OpenedFileStream opened = await OpenAsync(new FileDownloader(new HttpClient(inner), logger), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token"));

        Assert.Equal([LinkRead, ContentUrlRead], inner.Sent.Select(s => s.Url));
        Assert.Equal(ContentUrlRead, opened.SourceUrl);
        string warning = Assert.Single(logger.Warnings);
        Assert.Equal($"files: the file's sharing link couldn't be read (status {(int)linkStatus}, code {code}), so the SDK is reading its contentUrl on the developer's behalf", warning);
        Assert.DoesNotContain(SharingLink.OriginalString, warning, StringComparison.Ordinal);
        Assert.DoesNotContain(GraphShare.EncodeSharingUrl(SharingLink.OriginalString), warning, StringComparison.Ordinal);
        Assert.DoesNotContain(ContentUrl.OriginalString, warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// When the <c>contentUrl</c> read fails with a status too, its error is thrown, with every property kept, a message that says the sharing link was also tried, and the link read's error as its <see cref="Exception.InnerException"/>.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, typeof(FileAccessException))]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.Forbidden, typeof(FileAccessException))]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests, typeof(FileDownloadException))]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.NotFound, typeof(FileDownloadException))]
    public async Task ThrowsTheContentUrlError_WithTheLinkErrorAsItsCause_WhenBothReadsFail(HttpStatusCode linkStatus, HttpStatusCode contentUrlStatus, Type expected)
    {
        HostScriptedHandler inner = Routed(() => GraphError(linkStatus, "linkCode"), () =>
        {
            HttpResponseMessage response = GraphError(contentUrlStatus, "contentCode");
            if (contentUrlStatus == HttpStatusCode.TooManyRequests)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", "30");
            }

            return response;
        });

        Exception error = await Assert.ThrowsAnyAsync<Exception>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.IsType(expected, error);
        Assert.Equal(2, inner.Sent.Count);
        Assert.EndsWith($" The file's sharing link was also tried and failed (status {(int)linkStatus}, code linkCode); see InnerException.", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.InnerException);
        switch (error)
        {
            case FileAccessException access:
                Assert.Equal((int)contentUrlStatus, access.Status);
                Assert.Equal(FileActor.AgenticUser, access.Actor);
                Assert.Equal("contentCode", access.ErrorCode);
                Assert.Equal("contentCode: Graph said no.", access.Details);
                break;
            case FileDownloadException download:
                Assert.Equal((int)contentUrlStatus, download.Status);
                Assert.Equal("contentCode", download.ErrorCode);
                Assert.Equal("contentCode: Graph said no.", download.Details);
                Assert.Equal(contentUrlStatus, download.StatusCode);
                Assert.Equal(contentUrlStatus == HttpStatusCode.TooManyRequests ? FileDownloadReason.Throttled : FileDownloadReason.NotFound, download.Reason);
                Assert.Equal(contentUrlStatus == HttpStatusCode.TooManyRequests ? "30" : null, download.RetryAfter);
                break;
        }

        int innerStatus = error.InnerException switch
        {
            FileAccessException access => access.Status,
            FileDownloadException download => download.Status,
            _ => 0,
        };
        Assert.Equal((int)linkStatus, innerStatus);
    }

    /// <summary>A <c>contentUrl</c> read whose redirect to SharePoint is refused says so, plus that the sharing link was also tried.</summary>
    [Fact]
    public async Task SaysTheRedirectWasRefused_WhenTheFallbacksRedirectIsRefused()
    {
        HostScriptedHandler inner = new(r => r.RequestUri == LinkRead
            ? GraphError(HttpStatusCode.Forbidden, "accessDenied")
            : r.RequestUri!.Host == "graph.microsoft.com" ? RedirectTo("https://contoso.sharepoint.com/download") : Unauthorized());

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal(RedirectRefused + ". The file's sharing link was also tried and failed (status 403, code accessDenied); see InnerException.", error.Message);
        Assert.Equal(403, Assert.IsType<FileAccessException>(error.InnerException).Status);
    }

    /// <summary>The suffix starts its own sentence after a <c>contentUrl</c> error with no service text, whether or not that error's message ends in a period.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task StartsTheSuffixAsANewSentence(HttpStatusCode contentUrlStatus)
    {
        HostScriptedHandler inner = Routed(() => GraphError(HttpStatusCode.Forbidden, "accessDenied"), () => new HttpResponseMessage(contentUrlStatus));

        Exception error = await Assert.ThrowsAnyAsync<Exception>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        int at = error.Message.IndexOf(" The file's sharing link was also tried", StringComparison.Ordinal);
        Assert.True(at > 0, error.Message);
        Assert.Equal('.', error.Message[at - 1]);
        Assert.DoesNotContain(".. The file's", error.Message, StringComparison.Ordinal);
    }

    private const string LinkWithQuery = "https://contoso-my.sharepoint.com/:b:/g/personal/a/EaBcDeF?e=xYz12";
    private const string LinkPath = "https://contoso-my.sharepoint.com/:b:/g/personal/a/EaBcDeF";

    /// <summary>Answers the read of <see cref="LinkWithQuery"/> with <paramref name="status"/> and Graph's <paramref name="message"/>, and the <c>contentUrl</c> read with <paramref name="contentUrlStatus"/>.</summary>
    private static HostScriptedHandler GraphSays(HttpStatusCode status, string message, HttpStatusCode contentUrlStatus)
        => new(r => r.RequestUri!.OriginalString.Contains(GraphShare.EncodeSharingUrl(LinkWithQuery), StringComparison.Ordinal)
            ? new HttpResponseMessage(status) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message } }), Encoding.UTF8, "application/json") }
            : contentUrlStatus == HttpStatusCode.OK ? Bytes() : GraphError(contentUrlStatus, "accessDenied"));

    /// <summary>On a sharing link read, Graph's text keeps the link, the link without its query, and its encoded form out of the error's details and message.</summary>
    [Theory]
    [InlineData("The Web application at " + LinkWithQuery + " could not be found.")]
    [InlineData("The Web application at " + LinkPath + " could not be found.")]
    [InlineData("The Web application at https://CONTOSO-MY.SHAREPOINT.COM/:b:/g/personal/a/EaBcDeF could not be found.")]
    [InlineData("The Web application at https://contoso-my.sharepoint.com:443/:b:/g/personal/a/EaBcDeF/ could not be found.")]
    [InlineData(@"The Web application at https:\/\/contoso-my.sharepoint.com\/:b:\/g\/personal\/a\/EaBcDeF could not be found.")]
    [InlineData("The share {encoded} could not be found.")]
    [InlineData("{padding} The Web application at " + LinkWithQuery + " could not be found.")]
    public async Task KeepsTheLinkOutOfGraphsText_OnALinkRead(string message)
    {
        message = message
            .Replace("{encoded}", GraphShare.EncodeSharingUrl(LinkWithQuery), StringComparison.Ordinal)
            .Replace("{padding}", new string('x', 1940), StringComparison.Ordinal);

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new FileDownloader(new HttpClient(GraphSays(HttpStatusCode.NotFound, message, HttpStatusCode.NotFound))), new Uri(LinkWithQuery), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        FileDownloadException linkError = Assert.IsType<FileDownloadException>(error.InnerException);
        foreach (string text in new[] { linkError.Details ?? string.Empty, linkError.Message, error.Message })
        {
            Assert.DoesNotMatch("(?i)EaBcDeF|xYz12|personal", text);
            Assert.DoesNotContain(GraphShare.EncodeSharingUrl(LinkWithQuery), text, StringComparison.Ordinal);
        }

        Assert.Contains("redacted", linkError.Details, StringComparison.Ordinal);

        if (message.StartsWith('x'))
        {
            // The error body was cut inside the link, so the text ends before Graph's last words.
            Assert.DoesNotContain("could not be found", linkError.Details, StringComparison.Ordinal);
        }
    }

    /// <summary>Graph echoes an apostrophe in a file name as is, so the address is redacted past it.</summary>
    [Fact]
    public async Task RedactsAnAddressWithAnApostrophe_AsGraphEchoesIt()
    {
        string message = "The Web application at https://contoso-my.sharepoint.com/personal/a/Documents/Bob's%20Q4%20plan.docx could not be found. Verify that you have typed the URL correctly.";

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(GraphSays(HttpStatusCode.Forbidden, message, HttpStatusCode.Forbidden))), new Uri(LinkWithQuery), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: The Web application at redacted could not be found. Verify that you have typed the URL correctly.", Assert.IsType<FileAccessException>(error.InnerException).Details);
    }

    /// <summary>Every copy of the link and of its encoded form is replaced.</summary>
    [Fact]
    public async Task ReplacesEveryCopyOfTheLink_OnALinkRead()
    {
        string encoded = GraphShare.EncodeSharingUrl(LinkWithQuery);
        string message = $"The share {encoded} and {encoded}: the Web application at {LinkWithQuery} and {LinkPath} could not be found.";

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(GraphSays(HttpStatusCode.Forbidden, message, HttpStatusCode.Forbidden))), new Uri(LinkWithQuery), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: The share redacted and redacted: the Web application at redacted and redacted could not be found.", Assert.IsType<FileAccessException>(error.InnerException).Details);
    }

    /// <summary>A host with regular expression characters, such as an IPv6 address, is matched as written, so a lookalike address is kept.</summary>
    [Fact]
    public async Task MatchesTheLinksHostAsWritten()
    {
        const string link = "https://[::1]/:b:/g/personal/a/EaBcDeF";
        HostScriptedHandler inner = new(r => r.RequestUri!.OriginalString.Contains(GraphShare.EncodeSharingUrl(link), StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message = "Not at https://[::1]/:b:/g/personal/a/EaBcDeF or https://1/keep." } }), Encoding.UTF8, "application/json") }
            : GraphError(HttpStatusCode.Forbidden, "accessDenied"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), new Uri(link), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: Not at redacted or https://1/keep.", Assert.IsType<FileAccessException>(error.InnerException).Details);
    }

    /// <summary>A link on an international host is matched in its punycode form, the form a browser's URL parser gives.</summary>
    [Fact]
    public async Task MatchesAnInternationalHostInPunycode()
    {
        const string link = "https://bücher.example/:b:/g/personal/a/EaBcDeF";
        HostScriptedHandler inner = new(r => r.RequestUri!.OriginalString.Contains(GraphShare.EncodeSharingUrl(link), StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message = "Not at https://xn--bcher-kva.example/:b:/g/personal/a/EaBcDeF." } }), Encoding.UTF8, "application/json") }
            : GraphError(HttpStatusCode.Forbidden, "accessDenied"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), new Uri(link), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: Not at redacted", Assert.IsType<FileAccessException>(error.InnerException).Details);
    }

    /// <summary>A refused link read's details keep the link out too.</summary>
    [Fact]
    public async Task KeepsTheLinkOutOfARefusedLinkReadsDetails()
    {
        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(GraphSays(HttpStatusCode.Forbidden, "The Web application at " + LinkWithQuery + " could not be found.", HttpStatusCode.Forbidden))), new Uri(LinkWithQuery), ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: The Web application at redacted could not be found.", Assert.IsType<FileAccessException>(error.InnerException).Details);
    }

    /// <summary>A bot's Graph read through the obsolete overload keeps the file's address out of Graph's text too.</summary>
    [Fact]
    public async Task KeepsTheContentUrlOutOfGraphsText_OnABotsGraphRead()
    {
        string message = "The Web application at " + ContentUrl.OriginalString + " could not be found.";
        HostScriptedHandler inner = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message } }), Encoding.UTF8, "application/json") });

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenPublicAsync(new FileDownloader(new HttpClient(inner)), null, ContentUrl, Credential(FileActor.App, "app-token")));

        Assert.Equal("itemNotFound: The Web application at redacted could not be found.", error.Details);
    }

    /// <summary>An <c>error.code</c> that isn't shaped like a code is dropped: the errors, their messages and the fallback warning carry no code.</summary>
    [Fact]
    public async Task DropsAnErrorCodeThatIsNotShapedLikeOne()
    {
        const string code = "u!c2VjcmV0\\nx";
        HttpResponseMessage Refused() => new(HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":{\"code\":\"" + code + "\"}}", Encoding.UTF8, "application/json") };
        WarningLogger logger = new();

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(Routed(Refused, Refused)), logger), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        FileAccessException linkError = Assert.IsType<FileAccessException>(error.InnerException);
        Assert.Null(error.ErrorCode);
        Assert.Null(linkError.ErrorCode);
        Assert.All(new[] { error.Message, linkError.Message, Assert.Single(logger.Warnings) }, text => Assert.DoesNotContain("c2VjcmV0", text, StringComparison.Ordinal));
        Assert.Contains("(status 403)", Assert.Single(logger.Warnings), StringComparison.Ordinal);
    }

    /// <summary>A code is kept only when it's shaped like one: letters, digits, <c>.</c>, <c>_</c> or <c>-</c>, at most 64 characters.</summary>
    [Theory]
    [InlineData("item.Not_Found-1", true)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public async Task KeepsAnErrorCode_OnlyWhenItIsShapedLikeOne(string code, bool kept)
    {
        HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code, message = "Not found" } }), Encoding.UTF8, "application/json") };
        WarningLogger logger = new();

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new FileDownloader(new HttpClient(Routed(NotFound, NotFound)), logger), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        FileDownloadException linkError = Assert.IsType<FileDownloadException>(error.InnerException);
        Assert.Equal(kept ? code : null, linkError.ErrorCode);
        foreach (string text in new[] { System.Text.RegularExpressions.Regex.Replace(linkError.Message, @"\(service said: .*?\)", string.Empty), Assert.Single(logger.Warnings) })
        {
            Assert.Equal(kept, text.Contains($"code {code}", StringComparison.Ordinal));
        }
    }

    /// <summary>When Graph redirects the read to another host that refuses it, an address on that host in its text is redacted too.</summary>
    [Fact]
    public async Task KeepsTheRedirectHostsAddressOutOfTheText()
    {
        Uri contentUrl = new("https://fabrikam.sharepoint.com/personal/a/Documents/report.pdf");
        const string storage = "https://contoso-my.sharepoint.com/_layouts/15/download.aspx?UniqueId=1&tempauth=not-a-real-secret";
        HostScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com"
            ? RedirectTo(storage)
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "unauthenticated", message = $"Access to {storage} was denied." } }), Encoding.UTF8, "application/json") });

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(FollowingRedirects(inner), null, contentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("unauthenticated: Access to redacted was denied.", error.Details);
        Assert.DoesNotContain("not-a-real-secret", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A relative <c>contentUrl</c> that Graph refuses with text still throws the typed error, with its encoded links redacted.</summary>
    [Fact]
    public async Task ThrowsTheTypedError_ForARelativeContentUrlThatGraphRefuses()
    {
        HostScriptedHandler inner = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message = "The share u!cmVwb3J0LnBkZg could not be found." } }), Encoding.UTF8, "application/json") });

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), null, new Uri("report.pdf", UriKind.Relative), Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: The share redacted could not be found.", error.Details);
    }

    /// <summary>A <c>contentUrl</c> read, with no link or after a failed link read, keeps the <c>contentUrl</c> out of Graph's text too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsTheContentUrlOutOfGraphsText_OnAContentUrlRead(bool afterALinkRead)
    {
        // On another host than the sharing link, so only the contentUrl's own host can redact it.
        Uri contentUrl = new("https://fabrikam.sharepoint.com/personal/a/Documents/report.pdf");
        string message = "The Web application at " + contentUrl.OriginalString + " could not be found.";
        HostScriptedHandler inner = new(r => afterALinkRead && r.RequestUri == LinkRead
            ? GraphError(HttpStatusCode.NotFound, "itemNotFound")
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = new { code = "itemNotFound", message } }), Encoding.UTF8, "application/json") });

        FileDownloadException error = await Assert.ThrowsAsync<FileDownloadException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), afterALinkRead ? SharingLink : null, contentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal("itemNotFound: The Web application at redacted could not be found.", error.Details);
        Assert.DoesNotContain("report.pdf", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A <c>downloadUrl</c> with a <c>tempauth</c> query parameter, in any letter case, is a bot's file card: the <c>contentUrl</c> is read with no link request and no warning. <c>tempauth</c> in the path, the fragment or a value doesn't count.</summary>
    [Theory]
    [InlineData("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1&tempauth=v1.abc", false)]
    [InlineData("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?TempAuth=", false)]
    [InlineData("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?tempauth", false)]
    [InlineData("https://contoso.sharepoint.com/sites/a/tempauth/report.docx", true)]
    [InlineData("https://contoso.sharepoint.com/sites/a/report.docx#tempauth=v1", true)]
    [InlineData("https://contoso.sharepoint.com/sites/a/report.docx?x=tempauth", true)]
    public async Task ReadsTheContentUrl_ForADownloadUrlWithTempauth(string downloadUrl, bool readsTheLink)
    {
        HostScriptedHandler inner = new(_ => Bytes());
        WarningLogger logger = new();

        await using OpenedFileStream opened = await OpenAsync(new FileDownloader(new HttpClient(inner), logger), new Uri(downloadUrl), ContentUrl, Credential(FileActor.AgenticUser, "agent-token"));

        Assert.Equal(readsTheLink ? GraphShare.BuildDriveItemContentUrl(new Uri(downloadUrl)) : ContentUrlRead, Assert.Single(inner.Sent).Url);
        Assert.Empty(logger.Warnings);
    }

    /// <summary>A link read error without a code says only its status in the suffix.</summary>
    [Fact]
    public async Task SaysOnlyTheStatus_WhenTheLinkErrorHasNoCode()
    {
        HostScriptedHandler inner = Routed(() => new HttpResponseMessage(HttpStatusCode.Forbidden), () => GraphError(HttpStatusCode.Forbidden, "contentCode"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.EndsWith(" The file's sharing link was also tried and failed (status 403); see InnerException.", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A <c>contentUrl</c> read that fails without a status propagates unchanged: no suffix and no inner exception.</summary>
    [Fact]
    public async Task PropagatesTheFallbacksTransportFailure_Unchanged()
    {
        HttpRequestException transport = new("not-a-real-connection-failure");
        HostScriptedHandler inner = Routed(() => GraphError(HttpStatusCode.Forbidden, "accessDenied"), () => throw transport);

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner)), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Same(transport, error);
    }

    /// <summary>A link read that fails any other way throws its own error, with no warning and no <c>contentUrl</c> read.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task DoesNotFallBack_OnAnyOtherLinkReadFailure(HttpStatusCode linkStatus)
    {
        HostScriptedHandler inner = Routed(() => GraphError(linkStatus, "linkCode"), Bytes);
        WarningLogger logger = new();

        Exception error = await Assert.ThrowsAnyAsync<Exception>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner), logger), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Equal([LinkRead], inner.Sent.Select(s => s.Url));
        Assert.Empty(logger.Warnings);
        Assert.Null(error.InnerException);
    }

    /// <summary>A link read that gets no response throws, with no warning and no <c>contentUrl</c> read.</summary>
    [Fact]
    public async Task DoesNotFallBack_WhenTheLinkReadGetsNoResponse()
    {
        HostScriptedHandler inner = Routed(() => throw new HttpRequestException("not-a-real-connection-failure"), Bytes);
        WarningLogger logger = new();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => OpenAsync(new FileDownloader(new HttpClient(inner), logger), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token")));

        Assert.Single(inner.Sent);
        Assert.Empty(logger.Warnings);
    }

    /// <summary>
    /// A caller who cancels while the link read's error body is read, or during the <c>contentUrl</c> read, gets the cancellation itself, never wrapped.
    /// A cancel during the link read sends no <c>contentUrl</c> read and logs no warning.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SurfacesTheCallersCancel_DuringTheLinkReadOrTheFallback(bool duringTheLinkRead)
    {
        using CancellationTokenSource cancel = new();
        WarningLogger logger = new();
        HostScriptedHandler inner = Routed(
            () => duringTheLinkRead
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(new CancelAtEndStream(cancel, GraphErrorBody)) }
                : GraphError(HttpStatusCode.Forbidden, "accessDenied"),
            () =>
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            });

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FileDownloader(new HttpClient(inner), logger).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            SharingLink,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            Credential(FileActor.AgenticUser, "agent-token"),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));

        Assert.Null(error.InnerException);
        Assert.Equal(duringTheLinkRead ? 1 : 2, inner.Sent.Count);
        Assert.Equal(duringTheLinkRead ? 0 : 1, logger.Warnings.Count);
    }

    /// <summary>A caller who cancels while the fallback read's token is acquired gets the cancellation, and no <c>contentUrl</c> read is sent.</summary>
    [Fact]
    public async Task SurfacesTheCallersCancel_WhileTheFallbacksTokenIsAcquired()
    {
        using CancellationTokenSource cancel = new();
        WarningLogger logger = new();
        HostScriptedHandler inner = Routed(() => GraphError(HttpStatusCode.Forbidden, "accessDenied"), Bytes);
        int tokenCalls = 0;
        GraphCredential credential = new(FileActor.AgenticUser, _ =>
        {
            if (++tokenCalls == 2)
            {
                cancel.Cancel();
            }

            return Task.FromResult<string?>("agent-token");
        });

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FileDownloader(new HttpClient(inner), logger).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            SharingLink,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential,
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            cancel.Token));

        Assert.Null(error.InnerException);
        Assert.Equal(2, tokenCalls);
        Assert.Single(inner.Sent);
        Assert.Single(logger.Warnings);
    }

    /// <summary>The link read's response is released before the <c>contentUrl</c> read is sent.</summary>
    [Fact]
    public async Task ReleasesTheLinkResponse_BeforeTheContentUrlRead()
    {
        TrackedContent linkBody = new("""{"error":{"code":"accessDenied","message":"no"}}""");
        bool releasedFirst = false;
        HostScriptedHandler inner = Routed(
            () => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = linkBody },
            () =>
            {
                releasedFirst = linkBody.Disposed;
                return Bytes();
            });

        await using OpenedFileStream opened = await OpenAsync(new FileDownloader(new HttpClient(inner)), SharingLink, ContentUrl, Credential(FileActor.AgenticUser, "agent-token"));

        Assert.True(releasedFirst);
    }

    /// <summary>Content that records whether it was disposed.</summary>
    private sealed class TrackedContent(string body) : StringContent(body, Encoding.UTF8, "application/json")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    // ==================== the Graph route outside personal scope ====================

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task OpensForAnAgenticUser_InGroupChatAndChannel_AsOneSharesReadCarryingTheAgentToken(string scope)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), scope: new ConversationType(scope));

        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Contains($"/shares/{GraphShare.EncodeSharingUrl(ContentUrl.OriginalString)}/driveItem/content", url!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("agent-token", authorization, StringComparison.Ordinal);
        Assert.Equal("application/pdf; charset=utf-8", opened.ContentType);
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task StaysClosedToAnAppCredential_InGroupChatAndChannel_BeforeAnyRequest(string scope)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileScopeNotSupportedException error = await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, App(handler), scope: new ConversationType(scope)));

        Assert.Equal(new ConversationType(scope), error.Scope);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ReportsTheScope_NotAMissingCredential_WhenNoCredentialExists()
    {
        // In `personal` the same file fails as a credential problem. Here no identity could open the route, so naming a credential would send the reader after the wrong fix.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, null, scope: ConversationType.GroupChat));

        Assert.Empty(handler.Calls);
    }

    /// <summary>
    /// An agentic user's turn reads the file through Graph via its content URL, in every scope where the Graph route is open.
    /// That is the only request it sends, and the bot's SharePoint token is never requested.
    /// </summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task ReadsThroughGraph_OnAnAgenticUsersTurn(string scope)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        List<string> sharePointScopes = [];
        SharePointCredential sharePoint = new(
            (sharePointScope, _, _) =>
            {
                sharePointScopes.Add(sharePointScope);
                return Task.FromResult<string?>(FileDownloaderSharePointTests.SpToken);
            },
            "conversation-tenant");

        await using OpenedFileStream opened = await DownloaderFor(handler).OpenIncomingFileStreamAsync(
            new ConversationType(scope),
            DownloadUrl,
            ContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            Agentic(handler),
            AttachmentStyle.File,
            botApiCredential: null,
            sharePoint,
            "file-tenant",
            teamsTurn: true,
            CancellationToken.None);

        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Contains($"/shares/{GraphShare.EncodeSharingUrl(ContentUrl.OriginalString)}/driveItem/content", url!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("agent-token", authorization, StringComparison.Ordinal);
        Assert.Empty(sharePointScopes);
    }

    /// <summary>An agentic user's Graph read sends one <c>Prefer</c> value asking Graph to redeem a sharing link and keep the download on a Graph address.</summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task SendsOnePreferHeader_OnAnAgenticUsersGraphRead(string scope)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), scope: new ConversationType(scope));

        Assert.Equal(["redeemSharingLink, useGraphUrl"], Assert.Single(handler.Prefers));
    }

    /// <summary>A bot's download URL read and the obsolete public overload's Graph reads send no <c>Prefer</c>.</summary>
    [Fact]
    public async Task SendsNoPrefer_OnABotsDownloadUrlRead_OrAPublicOverloadGraphRead()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using (await OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, null))
        {
        }

        await using (await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, App(handler)))
        {
        }

        await using (await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), ConversationType.GroupChat))
        {
        }

        Assert.Equal(3, handler.Prefers.Count);
        Assert.All(handler.Prefers, Assert.Empty);
    }

    /// <summary>The obsolete public overload's Graph reads report their real address, since they never read a sharing link.</summary>
    [Fact]
    public async Task ReportsTheRealAddress_OnAPublicOverloadGraphRead()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream app = await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, App(handler));
        await using OpenedFileStream agentic = await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), ConversationType.GroupChat);

        Assert.Equal(GraphShare.BuildDriveItemContentUrl(ContentUrl), app.SourceUrl);
        Assert.Equal(GraphShare.BuildDriveItemContentUrl(ContentUrl), agentic.SourceUrl);
    }

    /// <summary>
    /// A file with no content URL on an agentic user's turn fails with the same error in every scope the turn can read from, without a request, even when it has a download URL.
    /// </summary>
    [Theory]
    [InlineData("personal", true)]
    [InlineData("personal", false)]
    [InlineData("groupChat", true)]
    [InlineData("groupChat", false)]
    [InlineData("channel", true)]
    [InlineData("channel", false)]
    public async Task FailsWithoutARequest_ForAFileWithNoContentUrl_OnAnAgenticUsersTurn(string scope, bool hasDownloadUrl)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(DownloaderFor(handler), hasDownloadUrl ? DownloadUrl : null, null, Agentic(handler), scope: new ConversationType(scope)));

        Assert.Equal("cannot download file: no content URL is available", error.Message);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsTheScope_ForAFileWithNoContentUrl_OnAnAgenticUsersTurn_InAnUnsupportedScope(bool hasDownloadUrl)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        ConversationType meeting = new("meeting");

        FileScopeNotSupportedException error = await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenAsync(DownloaderFor(handler), hasDownloadUrl ? DownloadUrl : null, null, Agentic(handler), scope: meeting));

        Assert.Equal(meeting, error.Scope);
        Assert.Empty(handler.Calls);
    }

    /// <summary>
    /// On any other turn a file is read only from its download URL. One with just a content URL is not read through Graph, whatever credential the turn carries.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoesNotReadThroughGraph_ForAFileWithOnlyAContentUrl_OnABotTurn(bool withAppCredential)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, withAppCredential ? App(handler) : null));

        Assert.Equal("cannot download personal file: no download URL is available", error.Message);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ReadsTheDownloadUrl_OnABotTurn()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, null);

        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(DownloadUrl, url);
        Assert.Null(authorization);
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task KeepsTheScopeError_ForAFileCarryingADownloadUrl_OnABotTurn(string scope)
    {
        // Graph is never substituted for a URL the platform supplied on a bot turn, and the pre-authorized route is unvalidated outside `personal`.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileScopeNotSupportedException error = await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, App(handler), scope: new ConversationType(scope)));

        Assert.Equal(new ConversationType(scope), error.Scope);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task StaysClosedInAScopeItDoesNotRecognize_EvenForAnAgenticUser()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));
        ConversationType meeting = new("meeting");

        FileScopeNotSupportedException error = await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), scope: meeting));

        Assert.Equal(meeting, error.Scope);
        Assert.Empty(handler.Calls);
    }

    // ==================== an expired pre-authorized URL ====================

    // No pre-authorized URL means no prior error to fall back to, so AccessDenied is the right answer here.
    [Fact]
    public async Task IsTerminal_ThrowsFileUrlExpired()
    {
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => OpenAsync(DownloaderFor(handler), DownloadUrl, null, App(handler)));
    }

    [Fact]
    public async Task StillThrowsFileUrlExpired_WhenNoCredentialExists()
    {
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, null));
    }

    [Fact]
    public async Task ThrowsFileUrlExpired_NotAGraphError_WhenTheAppNeverAdoptedGraph()
    {
        // The realistic shape of an existing bot: it has credentials, and real payloads always carry a contentUrl,
        // What it does not have is a consented Graph permission.
        // Reporting access-denied here would name a consent this app never asked for and would silently stop
        // matching any existing `catch (FileUrlExpiredException)`.
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));

        await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, Credential(FileActor.App, null)));

        // And it must not have spent a request finding that out.
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task ThrowsFileUrlExpired_WhenAcquiringTheTokenFailsOutright()
    {
        // An Entra or network failure during acquisition must not overwrite the more specific error the caller
        // already holds.
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));
        GraphCredential broken = new(FileActor.App, _ => throw new InvalidOperationException("AADSTS50034: tenant unreachable"));

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, broken));
    }

    [Fact]
    public async Task StillReportsNoGraphCredential_OnAFileThatNeverHadAUrl()
    {
        // With no pre-authorized URL there is no expiry to report, so Graph's own failure is the only true account
        // of what went wrong.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, null)));
        Assert.Equal(FileActor.AgenticUser, error.Actor);
    }

    [Fact]
    public async Task LeavesAnAppWithUnrelatedGraphConsent_OnItsExistingExpiryError()
    {
        // The regression this guards: every app now carries an app credential, so merely resolving a token is not
        // evidence the app opted into file access. A bot that consented to, say, User.Read.All for its own reasons
        // must not be pulled onto the Graph path and handed a different error type than it has always seen.
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));
        GraphCredential unrelated = Credential(FileActor.App, Jwt(new { roles = new[] { "User.Read.All" } }));

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => OpenAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, unrelated));

        // One call, not two: nothing is attempted after the URL lapses.
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task KeepsWhatTheServiceActuallySaid_OnADenial()
    {
        // `Reason` collapses an unconsented scope and a never-shared file into one AccessDenied, because the SDK
        // cannot tell them apart. The service can, and says so in prose, so dropping that text would destroy the
        // only signal that distinguishes them.
        RecordingHandler handler = new((HttpStatusCode.Forbidden, """{"error":{"code":"accessDenied","message":"The caller does not have permission"}}"""));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler)));
        Assert.Equal(403, error.Status);
        Assert.Equal("accessDenied: The caller does not have permission", error.Details);
    }

    [Fact]
    public async Task FallsBackToRawText_WhenTheServiceDoesNotReplyWithAGraphEnvelope()
    {
        // A 401 can come from the edge as HTML rather than Graph JSON, so the parser must not assume an envelope.
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, "<html><body>Access Denied</body></html>"));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler)));

        Assert.Equal("<html><body>Access Denied</body></html>", error.Details);
    }

    [Fact]
    public async Task TruncatesAnOversizedServiceErrorBody()
    {
        // These are streaming responses, so an unbounded read on an error path is a hazard. The bound is what keeps
        // it safe; without it a large body would land whole in an exception message.
        RecordingHandler handler = new((HttpStatusCode.Forbidden, new string('x', 8192)));

        FileAccessException error = await Assert.ThrowsAsync<FileAccessException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler)));

        Assert.Equal(2048, error.Details!.Length);
    }

    [Fact]
    public async Task PointsTheAgenticUserAtTheRemedyThatAppliesToIt()
    {
        // An agentic user gets Graph scopes from its blueprint, so the error links the Agent ID permission model.
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileCredentialException agentic = await Assert.ThrowsAsync<FileCredentialException>(
            () => OpenAsync(DownloaderFor(handler), null, ContentUrl, Credential(FileActor.AgenticUser, null)));

        Assert.Contains("https://learn.microsoft.com/entra/agent-id/concept-inheritable-permissions", agentic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsTheRereadReason_WhenAPriorFetchSucceeded()
    {
        RecordingHandler handler = new((HttpStatusCode.Unauthorized, null));

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => OpenAsync(DownloaderFor(handler), DownloadUrl, null, App(handler), priorFetchSucceeded: true));

        Assert.Equal(FileUrlExpiredReason.Reread, error.Reason);
    }

    // ==================== the public overloads ====================

    // These route on the URLs passed, as they always have, not on whose turn it is.

    [Fact]
    public async Task PublicOverload_ReadsAContentUrlThroughGraph_WithAnAppCredential_InPersonal()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, App(handler));

        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Contains($"/shares/{GraphShare.EncodeSharingUrl(ContentUrl.OriginalString)}/driveItem/content", url!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("Bearer app-token", authorization);
    }

    [Fact]
    public async Task PublicOverload_ReportsNoCredential_ForAContentUrlWithNoCredential_InPersonal()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await Assert.ThrowsAsync<FileCredentialException>(() => OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, null));

        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task PublicOverload_ReadsTheDownloadUrl_WithAnAgenticCredential_InPersonal()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenPublicAsync(DownloaderFor(handler), DownloadUrl, ContentUrl, Agentic(handler));

        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(DownloadUrl, url);
        Assert.Null(authorization);
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task PublicOverload_ReadsAContentUrlThroughGraph_WithAnAgenticCredential_InGroupChatAndChannel(string scope)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await using OpenedFileStream opened = await OpenPublicAsync(DownloaderFor(handler), null, ContentUrl, Agentic(handler), new ConversationType(scope));

        (_, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal("Bearer agent-token", authorization);
    }

    [Theory]
    [InlineData("groupChat", true, true)]
    [InlineData("groupChat", false, false)]
    [InlineData("channel", true, true)]
    [InlineData("channel", false, false)]
    public async Task PublicOverload_KeepsTheScopeError_InGroupChatAndChannel(string scope, bool agentic, bool withDownloadUrl)
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        await Assert.ThrowsAsync<FileScopeNotSupportedException>(
            () => OpenPublicAsync(DownloaderFor(handler), withDownloadUrl ? DownloadUrl : null, ContentUrl, agentic ? Agentic(handler) : App(handler), new ConversationType(scope)));

        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task PublicOverload_ReportsNoDownloadUrl_ForAFileWithNoUrls_InPersonal()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenPublicAsync(DownloaderFor(handler), null, null, Agentic(handler)));

        Assert.Equal("cannot download personal file: no download URL is available", error.Message);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task PublicOverload_ReportsNoCredential_ForADownloadUrlThatIsNotPreAuthorized()
    {
        RecordingHandler handler = new((HttpStatusCode.OK, null));

        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(
            () => OpenPublicAsync(DownloaderFor(handler), new Uri("https://contoso.sharepoint.com/personal/a/file.txt"), null, App(handler)));

        Assert.Equal(FileSharePointTokenReason.NoCredential, error.Reason);
        Assert.Equal("cannot download file: this overload sends no SharePoint token; use IncomingFile.DownloadAsync", error.Message);
        Assert.Empty(handler.Calls);
    }
}
