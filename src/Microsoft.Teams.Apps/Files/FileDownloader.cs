// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Diagnostics;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// A freshly opened, single-consumption byte stream plus the metadata resolved while opening it. Owns the underlying
/// <see cref="HttpResponseMessage"/>; disposing this stream releases the response and connection. Read-only and
/// non-seekable: it hands back the raw response body without leaking the response.
/// </summary>
public sealed class OpenedFileStream : Stream
{
    private readonly Stream _inner;
    private readonly HttpResponseMessage? _response;

    /// <summary>Initializes a new instance of the <see cref="OpenedFileStream"/> class. Internal: instances are produced by <see cref="FileDownloader"/>, which owns tying the response's lifetime to the stream.</summary>
    /// <param name="inner">The response body stream to wrap.</param>
    /// <param name="sourceUrl">The URL the bytes were fetched from.</param>
    /// <param name="contentType">MIME type resolved while opening.</param>
    /// <param name="response">The response whose lifetime is tied to this stream.</param>
    internal OpenedFileStream(Stream inner, Uri sourceUrl, string contentType, HttpResponseMessage? response = null)
    {
        _inner = inner;
        SourceUrl = sourceUrl;
        ContentType = contentType;
        _response = response;
    }

    /// <summary>
    /// The URL the bytes were fetched from.
    /// <para>On an agentic user's turn, when the file is read through its sharing link, the encoded link in the URL is replaced by <c>u!redacted</c>.</para>
    /// </summary>
    public Uri SourceUrl { get; }

    /// <summary>MIME type resolved from the response, falling back to the incoming file's.</summary>
    public string ContentType { get; }

    /// <inheritdoc />
    public override bool CanRead => _inner.CanRead;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

    /// <inheritdoc />
    public override int Read(Span<byte> buffer) => _inner.Read(buffer);

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _inner.ReadAsync(buffer, offset, count, cancellationToken);

    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _inner.ReadAsync(buffer, cancellationToken);

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
            _response?.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        _response?.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Opens byte streams for inbound files, keyed on conversation scope so every scope's receive path extends this one place rather than branching in callers.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="FileDownloader"/> class.
/// </remarks>
/// <param name="httpClient">Client used to fetch file bytes. Supplied by DI; must not be null.</param>
/// <param name="logger">Logger used to record which route produced the bytes. Which route ran is otherwise invisible from outside, and the two routes fail in different ways, so a developer diagnosing a download has no way to tell them apart without it.</param>
public sealed class FileDownloader(HttpClient httpClient, ILogger<FileDownloader>? logger = null)
{
    // Shared by apps built outside DI, where there is no factory to ask. Static so it is created once and never
    // disposed, which is the supported lifetime for a long-lived HttpClient.
    // Built the same way as the DI typed client, so a same-host redirect keeps its Authorization here too.
    private static readonly HttpClient SharedClient = new(new FileRedirectHandler { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } })
    {
        DefaultRequestHeaders = { { "User-Agent", Core.Http.BotHttpClient.UserAgent } },
    };

    /// <summary>How much of an error body to keep.</summary>
    private const int ErrorBodyLimit = 2048;

    /// <summary>How long an error body is waited on. It only refines the error, so a host that sends the status and then stalls the body must not hold the failure back.</summary>
    internal TimeSpan ErrorBodyTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A JSON content type, including <c>+json</c> types and SharePoint's <c>;odata=</c> parameters. The same pattern as the TypeScript and Python SDKs.</summary>
    private static readonly Regex JsonContentType = new(@"[/+]json\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>How long a redaction pattern may run on Graph's text.</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The shape a service error code takes.</summary>
    private static readonly Regex ServiceErrorCodeShape = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>An encoded sharing link, as Graph's <c>/shares</c> path takes it.</summary>
    private static readonly Regex EncodedSharingLink = new("u![A-Za-z0-9_-]+", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>The query parameter that makes a download URL pre-authorized.</summary>
    private const string PreAuthorizedParameter = "tempauth";

    /// <summary>The message on the public <c>OpenFileStreamAsync</c> overloads.</summary>
    private const string ObsoleteOpenFileStreamMessage = "This overload sends no SharePoint token, so it reads only pre-authorized download URLs. Use IncomingFile.DownloadAsync() from context.Files instead.";
    /// <summary>The diagnostic ID on the public <c>OpenFileStreamAsync</c> overloads, named like the repo's Experimental IDs, so callers can suppress just this warning.</summary>
    private const string ObsoleteOpenFileStreamDiagnosticId = "ObsoleteTeamsOpenFileStream";

    /// <summary>The public overloads send no SharePoint token. Checked by reference, so they get their own <see cref="FileSharePointTokenReason.NoCredential"/> message.</summary>
    private static readonly SharePointCredential NoSharePointCredential = new(
        (_, _, _) => Task.FromResult<string?>(null),
        conversationTenantId: null,
        () => Task.FromResult<string?>(Telemetry.AuthCredentialKinds.None));

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly ILogger _logger = logger ?? NullLogger<FileDownloader>.Instance;

    /// <summary>
    /// The <c>Prefer</c> value sent on every Graph read on an agentic user's turn.
    /// <para><c>redeemSharingLink</c> asks Graph to redeem a sharing link for the agentic user.</para>
    /// <para><c>useGraphUrl</c> asks Graph to keep the download on a Graph address rather than redirecting to SharePoint, where the tenant supports it.</para>
    /// <para>Redeeming adds the agentic user to the file's access list.</para>
    /// <para>Graph ignores either value where it does not apply.</para>
    /// </summary>
    private const string AgenticUserGraphPrefer = "redeemSharingLink, useGraphUrl";

    /// <summary>
    /// A downloader backed by a process-wide <see cref="HttpClient"/>, for apps constructed directly rather than through the hosting extensions.
    /// Prefer the DI-registered typed client.
    /// </summary>
    internal static FileDownloader CreateDefault() => new(SharedClient);

    /// <summary>Whether this downloader is backed by the process-wide client from <see cref="CreateDefault"/> rather than a DI-managed one.</summary>
    internal bool UsesSharedClient => ReferenceEquals(_httpClient, SharedClient);

    /// <summary>
    /// Whether an agentic user's file may be read through Graph in this scope: <c>personal</c>, <c>groupChat</c> or <c>channel</c>. Any other scope stays closed.
    /// <para>Shared by the attachment mapper and the download dispatcher so the two cannot drift: a file <see cref="FilesAccessor.ListAsync(CancellationToken)"/> surfaces on an agentic user's turn is always one <see cref="IncomingFile.DownloadAsync"/> will open.</para>
    /// </summary>
    /// <param name="scope">Conversation scope the file arrived in.</param>
    internal static bool IsGraphRouteOpen(ConversationType? scope)
        => scope == ConversationType.Personal || scope == ConversationType.GroupChat || scope == ConversationType.Channel;

    /// <summary>Open a byte stream for an inbound file through its pre-authorized download URL. Only <c>personal</c> opens this way, and every other scope throws <see cref="FileScopeNotSupportedException"/>: the Graph route that serves an agentic user's <c>groupChat</c> and <c>channel</c> files needs the <c>contentUrl</c> and credential that only the full overload takes. A download URL that isn't pre-authorized throws <see cref="FileSharePointTokenException"/>, because this overload sends no SharePoint token.
    /// <para>This overload doesn't read an agentic user's sharing link.</para>
    /// <para>Obsolete: use <see cref="IncomingFile.DownloadAsync"/> from <c>context.Files</c>. This overload will become internal in a later release.</para></summary>
    [Obsolete(ObsoleteOpenFileStreamMessage, DiagnosticId = ObsoleteOpenFileStreamDiagnosticId)]
    public Task<OpenedFileStream> OpenFileStreamAsync(
        ConversationType? scope,
        Uri? downloadUrl,
        string? contentType,
        bool priorFetchSucceeded,
        CancellationToken cancellationToken)
        => OpenFileStreamAsync(scope, downloadUrl, contentUrl: null, contentType, priorFetchSucceeded, credential: null, cancellationToken);

    /// <summary>
    /// Open a byte stream for an inbound file, resolving it through Microsoft Graph when the pre-authorized download URL is absent.
    /// <para><c>personal</c> takes either route. In <c>groupChat</c> and <c>channel</c>, a file is read only through Graph, and only on an agentic user's turn, with that agentic user's credential. A <c>personal</c> download URL that isn't pre-authorized throws <see cref="FileSharePointTokenException"/>, because this overload sends no SharePoint token. Everything else throws <see cref="FileScopeNotSupportedException"/>.</para>
    /// <para>This overload doesn't read an agentic user's sharing link.</para>
    /// <para>Obsolete: use <see cref="IncomingFile.DownloadAsync"/> from <c>context.Files</c>. This overload will become internal in a later release.</para>
    /// </summary>
    /// <param name="scope">Conversation scope; the dispatcher is keyed on this.</param>
    /// <param name="downloadUrl">Short-lived, pre-authorized download URL (personal scope).</param>
    /// <param name="contentUrl">Browsable URL to the item, used as the Graph sharing locator when no <paramref name="downloadUrl"/> is present.</param>
    /// <param name="contentType">MIME type reported by the incoming file, used as a fallback when the response omits one.</param>
    /// <param name="priorFetchSucceeded">Whether an earlier fetch through the same handle already succeeded.</param>
    /// <param name="credential">Credential used for the Graph fetch path. Absent means no Graph route is available, so an expired URL cannot be recovered.</param>
    /// <param name="cancellationToken">A token to cancel opening the stream.</param>
    [Obsolete(ObsoleteOpenFileStreamMessage, DiagnosticId = ObsoleteOpenFileStreamDiagnosticId)]
    public Task<OpenedFileStream> OpenFileStreamAsync(
        ConversationType? scope,
        Uri? downloadUrl,
        Uri? contentUrl,
        string? contentType,
        bool priorFetchSucceeded,
        GraphCredential? credential,
        CancellationToken cancellationToken)
        => OpenFileStreamAsync(scope, downloadUrl, contentUrl, contentType, priorFetchSucceeded, credential, attachmentStyle: null, botApiCredential: null, cancellationToken);

    /// <summary>
    /// Open a byte stream for an inbound file or inline image.
    /// <para>An <c>inlineImage</c> is read from <c>contentUrl</c> with the Bot API credential, in any scope.
    /// Every other file opens as the overload without <paramref name="attachmentStyle"/> describes.
    /// A <c>personal</c> download URL that isn't pre-authorized throws <see cref="FileSharePointTokenException"/>, because this overload sends no SharePoint token.</para>
    /// <para>This overload doesn't read an agentic user's sharing link.</para>
    /// <para>Obsolete: use <see cref="IncomingFile.DownloadAsync"/> from <c>context.Files</c>. This overload will become internal in a later release.</para>
    /// </summary>
    /// <param name="scope">Conversation scope; the dispatcher is keyed on this.</param>
    /// <param name="downloadUrl">Short-lived, pre-authorized download URL (personal scope).</param>
    /// <param name="contentUrl">Browsable URL to the item, used as the Graph sharing locator when no <paramref name="downloadUrl"/> is present. For an inline image, it is the image's Bot API location instead.</param>
    /// <param name="contentType">MIME type reported by the incoming file, used as a fallback when the response omits one.</param>
    /// <param name="priorFetchSucceeded">Whether an earlier fetch through the same handle already succeeded.</param>
    /// <param name="credential">Credential used for the Graph fetch path. Absent means no Graph route is available, so an expired URL cannot be recovered.</param>
    /// <param name="attachmentStyle">How the file was attached; see <see cref="AttachmentStyle"/>. Defaults to <c>file</c>.</param>
    /// <param name="botApiCredential">Credential used for inline images. Absent means inline images cannot be downloaded.</param>
    /// <param name="cancellationToken">A token to cancel opening the stream.</param>
    [Obsolete(ObsoleteOpenFileStreamMessage, DiagnosticId = ObsoleteOpenFileStreamDiagnosticId)]
    public Task<OpenedFileStream> OpenFileStreamAsync(
        ConversationType? scope,
        Uri? downloadUrl,
        Uri? contentUrl,
        string? contentType,
        bool priorFetchSucceeded,
        GraphCredential? credential,
        AttachmentStyle? attachmentStyle,
        BotApiCredential? botApiCredential,
        CancellationToken cancellationToken)
    {
        // Inline images live on the Bot API, so neither file route nor its scope restriction applies.
        if (attachmentStyle == AttachmentStyle.InlineImage)
        {
            return OpenInlineImageStreamAsync(contentUrl, contentType, botApiCredential, cancellationToken);
        }

        // These overloads route on which URLs the caller passes, not on whose turn it is.
        if (scope == ConversationType.Personal)
        {
            if (downloadUrl is null && contentUrl is not null)
            {
                return OpenGraphFileStreamAsync(contentUrl, contentType, credential, prefer: null, route: null, span: null, cancellationToken);
            }

            return OpenPersonalFileStreamAsync(downloadUrl, contentType, priorFetchSucceeded, NoSharePointCredential, tenantId: null, teamsTurn: true, cancellationToken);
        }

        // A `downloadUrl` outside `personal` keeps the scope error: that route is unvalidated there, and Graph is never substituted for a URL the platform supplied.
        if (downloadUrl is null && contentUrl is not null && credential?.Actor == FileActor.AgenticUser && IsGraphRouteOpen(scope))
        {
            return OpenGraphFileStreamAsync(contentUrl, contentType, credential, prefer: null, route: null, span: null, cancellationToken);
        }

        throw new FileScopeNotSupportedException(scope);
    }

    /// <summary>
    /// Open a byte stream for a file from <c>context.Files</c>.
    /// <para>An <c>inlineImage</c> is read from <c>contentUrl</c> with the Bot API credential, in any scope.
    /// On an agentic user's turn, a file is read as that user through Graph, by its sharing link when the card has one and otherwise by its <c>contentUrl</c>, in <c>personal</c>, <c>groupChat</c> and <c>channel</c>. On any other turn, a <c>personal</c> file is read from its <c>downloadUrl</c>, with the app-only SharePoint token from <paramref name="sharePointCredential"/>, acquired in <paramref name="tenantId"/>: the bot's own, or on an agentic app instance's turn the agentic app instance's own. Everything else throws <see cref="FileScopeNotSupportedException"/>.</para>
    /// </summary>
    /// <param name="scope">Conversation scope the file arrived in.</param>
    /// <param name="downloadUrl">Short-lived download URL (personal scope). On an agentic user's turn, the file's sharing link when it is one.</param>
    /// <param name="contentUrl">Browsable URL to the item. Required on an agentic user's turn: read through Graph when there's no sharing link, and after a link read that fails with 400, 403 or 404. For an inline image, it is the image's Bot API location instead.</param>
    /// <param name="contentType">MIME type reported by the incoming file, used as a fallback when the response omits one.</param>
    /// <param name="priorFetchSucceeded">Whether an earlier fetch through the same handle already succeeded.</param>
    /// <param name="credential">The agentic user's Graph credential on an agentic user's turn, otherwise <c>null</c>.</param>
    /// <param name="attachmentStyle">How the file was attached; see <see cref="AttachmentStyle"/>. Defaults to <c>file</c>.</param>
    /// <param name="botApiCredential">Credential used for inline images. Absent means inline images cannot be downloaded.</param>
    /// <param name="sharePointCredential">Credential for a personal file's download URL: the bot's on a bot turn, or the agentic app instance's own on an agentic app instance's turn. An agentic user's turn, or a recipient with an agentic ID but no agentic app ID, has none, and the bot's token is never sent in place of an agentic app instance's: only a pre-authorized download URL is fetched, without a token, and any other URL fails without a request.</param>
    /// <param name="tenantId">The tenant to acquire the SharePoint token for the download URL in, from the attachment. When absent, the credential's conversation tenant is used. On an agentic user's turn, a card that names a tenant is a bot's file card, so its <paramref name="downloadUrl"/> is not read as a sharing link.</param>
    /// <param name="teamsTurn">Whether the turn is from Teams. When <c>false</c>, says why there's no SharePoint credential.</param>
    /// <param name="cancellationToken">A token to cancel opening the stream.</param>
    internal Task<OpenedFileStream> OpenIncomingFileStreamAsync(
        ConversationType? scope,
        Uri? downloadUrl,
        Uri? contentUrl,
        string? contentType,
        bool priorFetchSucceeded,
        GraphCredential? credential,
        AttachmentStyle? attachmentStyle,
        BotApiCredential? botApiCredential,
        SharePointCredential? sharePointCredential,
        string? tenantId,
        bool teamsTurn,
        CancellationToken cancellationToken)
    {
        // Inline images live on the Bot API, so neither file route nor its scope restriction applies.
        if (attachmentStyle == AttachmentStyle.InlineImage)
        {
            return OpenInlineImageStreamAsync(contentUrl, contentType, botApiCredential, cancellationToken);
        }

        if (credential?.Actor == FileActor.AgenticUser)
        {
            if (!IsGraphRouteOpen(scope))
            {
                throw new FileScopeNotSupportedException(scope);
            }

            return OpenAgenticFileStreamAsync(contentUrl, SharingLinkOf(downloadUrl, tenantId), contentType, credential, cancellationToken);
        }

        if (scope == ConversationType.Personal)
        {
            return OpenPersonalFileStreamAsync(downloadUrl, contentType, priorFetchSucceeded, sharePointCredential, tenantId, teamsTurn, cancellationToken);
        }

        throw new FileScopeNotSupportedException(scope);
    }

    /// <summary>
    /// Read a file on an agentic user's turn, through Graph by its sharing link or its <c>contentUrl</c>, as the agentic user.
    /// <para>No SharePoint token is requested or sent here.</para>
    /// <para>A file with no <c>contentUrl</c> throws <see cref="InvalidOperationException"/>.</para>
    /// </summary>
    private async Task<OpenedFileStream> OpenAgenticFileStreamAsync(
        Uri? contentUrl,
        Uri? sharingLink,
        string? contentType,
        GraphCredential credential,
        CancellationToken cancellationToken)
    {
        if (contentUrl is null)
        {
            throw new InvalidOperationException("cannot download file: no content URL is available");
        }

        using Activity? span = AppsTelemetry.Source.StartActivity(AppsTelemetry.Spans.FilesDownload, ActivityKind.Internal);
        string route = sharingLink is not null ? AppsTelemetry.FilesDownloadRoutes.Link : AppsTelemetry.FilesDownloadRoutes.ContentUrl;
        span?.SetTag(AppsTelemetry.Tags.FilesDownloadRoute, route);

        try
        {
            return sharingLink is null
                ? await OpenGraphFileStreamAsync(contentUrl, contentType, credential, AgenticUserGraphPrefer, route, span, cancellationToken).ConfigureAwait(false)
                : await ReadLinkFallingBackToContentUrlAsync(sharingLink, contentUrl, contentType, credential, span, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // No description and no exception event: the message can carry the service's own text.
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    /// <summary>
    /// Read a file by its sharing link, and when the link read gets a <c>400</c>, <c>403</c> or <c>404</c>, by its <c>contentUrl</c> once.
    /// <para>When both reads fail with a status, the <c>contentUrl</c> read's error is thrown, with the link read's error as its <see cref="Exception.InnerException"/>.</para>
    /// </summary>
    private async Task<OpenedFileStream> ReadLinkFallingBackToContentUrlAsync(
        Uri sharingLink,
        Uri contentUrl,
        string? contentType,
        GraphCredential credential,
        Activity? span,
        CancellationToken cancellationToken)
    {
        try
        {
            return await OpenGraphFileStreamAsync(sharingLink, contentType, credential, AgenticUserGraphPrefer, AppsTelemetry.FilesDownloadRoutes.Link, span, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception linkError) when (IsFallbackStatus(linkError, out int linkStatus, out string? linkCode))
        {
            string answer = string.IsNullOrEmpty(linkCode) ? $"status {linkStatus}" : $"status {linkStatus}, code {linkCode}";
            _logger.LogWarning("files: the file's sharing link couldn't be read ({Answer}), so the SDK is reading its contentUrl on the developer's behalf", answer);

            // The span records the read that produced the result, plus the link read's status.
            span?.SetTag(AppsTelemetry.Tags.HttpResponseStatusCode, null);
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorReason, null);
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorCode, null);
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadRoute, AppsTelemetry.FilesDownloadRoutes.Fallback);
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadLinkStatus, linkStatus);

            string suffix = $" The file's sharing link was also tried and failed ({answer}); see InnerException.";

            try
            {
                return await OpenGraphFileStreamAsync(contentUrl, contentType, credential, AgenticUserGraphPrefer, AppsTelemetry.FilesDownloadRoutes.Fallback, span, cancellationToken).ConfigureAwait(false);
            }
            catch (FileAccessException contentUrlError)
            {
                throw new FileAccessException(contentUrlError, SentenceBreak(contentUrlError.Message) + suffix, linkError);
            }
            catch (FileDownloadException contentUrlError)
            {
                throw new FileDownloadException(contentUrlError, SentenceBreak(contentUrlError.Message) + suffix, linkError);
            }
        }
    }

    /// <summary>A period when <paramref name="message"/> doesn't already end with one, so a suffix starts a new sentence.</summary>
    private static string SentenceBreak(string message) => message.EndsWith('.') ? string.Empty : ".";

    /// <summary>Whether a failed link read is one the <c>contentUrl</c> read is tried after: a <c>403</c>, or a <c>400</c> or <c>404</c>.</summary>
    private static bool IsFallbackStatus(Exception error, out int status, out string? errorCode)
    {
        (status, errorCode) = error switch
        {
            FileAccessException { Status: 403 } access => (access.Status, access.ErrorCode),
            FileDownloadException { Status: 400 or 404 } download => (download.Status, download.ErrorCode),
            _ => (0, null),
        };

        return status != 0;
    }

    private static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\v', '\f', '\r'];

    /// <summary>
    /// The sharing link an agentic user's file is read by: the card's trimmed <paramref name="downloadUrl"/>, when it starts with <c>https://</c> in any letter case.
    /// A bot's file card has none: one that names a tenant, or whose <paramref name="downloadUrl"/> has a <c>tempauth</c> parameter.
    /// Its file is read by <see cref="IncomingFile.ContentUrl"/>.
    /// </summary>
    internal static Uri? SharingLinkOf(Uri? downloadUrl, string? tenantId)
    {
        if (!string.IsNullOrEmpty(tenantId?.Trim(AsciiWhitespace)))
        {
            return null;
        }

        string link = downloadUrl?.OriginalString.Trim(AsciiWhitespace) ?? string.Empty;
        return link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) && !IsPreAuthorizedUrl(uri) ? uri : null;
    }

    private async Task<OpenedFileStream> OpenPersonalFileStreamAsync(
        Uri? downloadUrl,
        string? contentType,
        bool priorFetchSucceeded,
        SharePointCredential? sharePointCredential,
        string? tenantId,
        bool teamsTurn,
        CancellationToken cancellationToken)
    {
        if (downloadUrl is null)
        {
            throw new InvalidOperationException("cannot download personal file: no download URL is available");
        }

        if (!downloadUrl.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("cannot download file: download URL must use https");
        }

        using Activity? span = AppsTelemetry.Source.StartActivity(AppsTelemetry.Spans.FilesDownload, ActivityKind.Internal);

        try
        {
            return await FetchPersonalFileAsync(downloadUrl, contentType, priorFetchSucceeded, sharePointCredential, tenantId, teamsTurn, span, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            span.RecordException(ex);
            throw;
        }
    }

    /// <summary>
    /// Fetch a personal file's download URL, with the bot's app-only SharePoint token when one can be acquired, and record on <paramref name="span"/> whether a token was sent and the response's status.
    /// <para>Without a token, only a pre-authorized URL is sent. Any other URL throws <see cref="FileSharePointTokenException"/> without a request, because SharePoint would reject it. A response whose status isn't a success throws <see cref="FileUrlExpiredException"/>, <see cref="FileAccessException"/> or <see cref="FileDownloadException"/>.</para>
    /// </summary>
    private async Task<OpenedFileStream> FetchPersonalFileAsync(
        Uri downloadUrl,
        string? contentType,
        bool priorFetchSucceeded,
        SharePointCredential? sharePointCredential,
        string? tenantId,
        bool teamsTurn,
        Activity? span,
        CancellationToken cancellationToken)
    {
        // A caller that already gave up isn't sent a token request either.
        cancellationToken.ThrowIfCancellationRequested();

        (string? token, FileSharePointTokenReason? noTokenReason, string? noTokenMessage, string? credentialKind, Exception? tokenFailure) =
            await TryResolveSharePointTokenAsync(downloadUrl, tenantId, sharePointCredential, teamsTurn, cancellationToken).ConfigureAwait(false);

        bool preAuthorized = IsPreAuthorizedUrl(downloadUrl);
        bool stopped = token is null && !preAuthorized;

        // Low-cardinality only, since the counter shares them. Never the URL, which can carry a credential of its own.
        TagList tags = new()
        {
            { AppsTelemetry.Tags.FilesDownloadToken, token is null ? AppsTelemetry.FilesDownloadTokens.NotSent : AppsTelemetry.FilesDownloadTokens.Sent },
            { AppsTelemetry.Tags.FilesDownloadUrlPreAuthorized, preAuthorized },
            { AppsTelemetry.Tags.FilesDownloadStopped, stopped },
        };

        if (noTokenReason is { } reason)
        {
            tags.Add(AppsTelemetry.Tags.FilesDownloadNoTokenReason, NoTokenReasonTag(reason));
        }

        if (credentialKind is not null)
        {
            tags.Add(AppsTelemetry.Tags.AuthCredentialKind, credentialKind);
        }

        foreach (KeyValuePair<string, object?> tag in tags)
        {
            span?.SetTag(tag.Key, tag.Value);
        }

        // Acquiring the token can take a network round trip, so a caller that gave up meanwhile is not sent the request.
        cancellationToken.ThrowIfCancellationRequested();

        if (stopped)
        {
            // Only a pre-authorized URL works without a token. SharePoint would reject any other with a 401 that doesn't say why, so the request isn't sent and the error says why instead.
            AppsTelemetry.FilesDownloadRequests.Add(1, tags);
            FileSharePointTokenReason stopReason = noTokenReason ?? FileSharePointTokenReason.CredentialFailed;
            if (noTokenMessage is not null)
            {
                throw new FileSharePointTokenException(stopReason, noTokenMessage, tokenFailure);
            }

            throw tokenFailure is null
                ? new FileSharePointTokenException(stopReason)
                : new FileSharePointTokenException(stopReason, tokenFailure);
        }

        if (token is null)
        {
            _logger.LogDebug("files: no SharePoint token, so the pre-authorized download URL is sent without one");
        }

        // Send only the credential's SharePoint token, the bot's or the agentic app instance's, or nothing.
        // Authentication belongs to the branch, never to the downloader: each path sets the header on its own request, so a shared client stays credential-free.
        // This is also why file auth is not a DelegatingHandler, which is the usual shape. A handler authenticates every request on its client, and each path here sends a different token, or none.
        using HttpRequestMessage request = new(HttpMethod.Get, downloadUrl);

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage response;

        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // No response, so the counter says whether the caller gave up or the request failed on the way.
            string errorReason = ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? AppsTelemetry.FilesDownloadErrorReasons.Cancelled
                : AppsTelemetry.FilesDownloadErrorReasons.Network;
            tags.Add(AppsTelemetry.Tags.FilesDownloadErrorReason, errorReason);
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorReason, errorReason);
            AppsTelemetry.FilesDownloadRequests.Add(1, tags);
            throw;
        }

        int status = (int)response.StatusCode;
        tags.Add(AppsTelemetry.Tags.HttpResponseStatusCode, status);
        span?.SetTag(AppsTelemetry.Tags.HttpResponseStatusCode, status);

        try
        {
            EnsureFinalHopIsHttps(response);

            if (!response.IsSuccessStatusCode)
            {
                // Only a small JSON body's error code is kept, never the body. Any other body, such as SharePoint's HTML 401, carries no code and is released unread when the response is disposed.
                string? errorCode = IsJsonContentType(response.Content.Headers.ContentType)
                    ? ExtractServiceErrorCode(await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false))
                    : null;

                (Exception error, string errorReason, string? urlExpired) =
                    DownloadUrlError(downloadUrl, status, tokenSent: token is not null, priorFetchSucceeded, errorCode, RetryAfterOf(response));

                // Added before the request is counted, so the counter gets them too.
                if (urlExpired is not null)
                {
                    tags.Add(AppsTelemetry.Tags.FilesDownloadUrlExpired, urlExpired);
                    span?.SetTag(AppsTelemetry.Tags.FilesDownloadUrlExpired, urlExpired);
                }

                tags.Add(AppsTelemetry.Tags.FilesDownloadErrorReason, errorReason);
                span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorReason, errorReason);

                if (errorCode is not null)
                {
                    // On the span only, because the counter's tags have to stay low-cardinality.
                    span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorCode, errorCode);
                }

                throw error;
            }

            string resolvedContentType = response.Content.Headers.ContentType?.ToString()
                ?? contentType
                ?? "application/octet-stream";

            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            return new OpenedFileStream(stream, downloadUrl, resolvedContentType, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        finally
        {
            // Counted once whatever happened, after a failure's tags were added. A redirect that left https was still sent, so it's counted too.
            AppsTelemetry.FilesDownloadRequests.Add(1, tags);
        }
    }

    /// <summary>
    /// The exception for a download URL request whose status isn't a success, with the <see cref="AppsTelemetry.Tags.FilesDownloadErrorReason"/> and <see cref="AppsTelemetry.Tags.FilesDownloadUrlExpired"/> values that say why.
    /// <para>After a <c>401</c> or <c>403</c>, the URL's expiry tells an expired URL from a refused request. With no token sent, the URL's own grant is all that authorized it, so it's expired unless the grant is still valid. With a token sent, it's expired only when the grant has passed. The expiry is read only after the refusal, never before sending, because the bot's clock and SharePoint's can differ.</para>
    /// </summary>
    private static (Exception Error, string ErrorReason, string? UrlExpired) DownloadUrlError(
        Uri downloadUrl,
        int status,
        bool tokenSent,
        bool priorFetchSucceeded,
        string? errorCode,
        string? retryAfter)
    {
        if (status is 401 or 403)
        {
            UrlExpiry expiry = DownloadUrlExpiry.ExpiryOf(downloadUrl);
            string urlExpired = UrlExpiredTag(expiry);

            // An expired URL is terminal. The SDK doesn't fall back to another identity on the developer's behalf, so the file has to be sent again.
            return expiry == UrlExpiry.Expired || (!tokenSent && expiry == UrlExpiry.Unknown)
                ? (new FileUrlExpiredException(priorFetchSucceeded ? FileUrlExpiredReason.Reread : FileUrlExpiredReason.FirstFetch), AppsTelemetry.FilesDownloadErrorReasons.Expired, urlExpired)
                : (FileAccessException.DownloadUrlRefused(status, errorCode, expiryKnown: expiry == UrlExpiry.Fresh), AppsTelemetry.FilesDownloadErrorReasons.Refused, urlExpired);
        }

        FileDownloadReason reason = DownloadReasonOf(status, retryAfter);
        return (new FileDownloadException(reason, status, errorCode, retryAfter), ErrorReasonTag(reason), null);
    }

    /// <summary>
    /// Fetch bytes by resolving the item through Graph's <c>/shares</c> endpoint.
    /// <para>Unlike a personal pre-authorized download URL, which is fetched without a token when none can be acquired, this is an ordinary authenticated Graph call and fails without a bearer token.</para>
    /// </summary>
    /// <param name="sharingUrl">Browsable URL to the item, used as the Graph sharing locator.</param>
    /// <param name="contentType">MIME type reported by the incoming file, used as a fallback when the response omits one.</param>
    /// <param name="credential">Credential used for the Graph fetch.</param>
    /// <param name="prefer">The <c>Prefer</c> value to send, or <c>null</c> to send none.</param>
    /// <param name="route">The <see cref="AppsTelemetry.Tags.FilesDownloadRoute"/> value recorded for the request, or <c>null</c> to record nothing. On the link route, <paramref name="sharingUrl"/> is the file's sharing link, whose encoded form is replaced by <c>u!redacted</c> in the returned stream's source URL.</param>
    /// <param name="span">The download's span, which gets the request's tags.</param>
    /// <param name="cancellationToken">A token to cancel opening the stream.</param>
    private async Task<OpenedFileStream> OpenGraphFileStreamAsync(
        Uri sharingUrl,
        string? contentType,
        GraphCredential? credential,
        string? prefer,
        string? route,
        Activity? span,
        CancellationToken cancellationToken)
    {
        // Only the agentic user's read checks before acquiring and sending, so the obsolete overloads keep their behavior.
        if (route is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        FileActor? actor = credential?.Actor;
        (string? token, string? tokenFailure, bool unexpectedActivity) = await TryResolveTokenAsync(credential, stopsOnCancel: route is not null, cancellationToken).ConfigureAwait(false);

        if (unexpectedActivity)
        {
            throw new FileCredentialException(actor, tokenFailure, $"cannot fetch file bytes through Graph: unexpected activity: {tokenFailure}");
        }

        // The permissions guidance below is for a token without file permissions, not for a token that couldn't be acquired.
        if (tokenFailure is not null && actor == FileActor.AgenticUser)
        {
            throw new FileCredentialException(
                actor,
                tokenFailure,
                tokenFailure.Length == 0
                    ? "cannot fetch file bytes through Graph: the agentic user's token could not be acquired"
                    : $"cannot fetch file bytes through Graph: the agentic user's token could not be acquired ({tokenFailure})");
        }

        // Detectable before any HTTP call, so a missing consent names itself instead of arriving as an opaque Graph 401.
        if (token is null || CarriesNoGraphPermissions(token))
        {
            // An app credential, reachable only through the obsolete public overloads, gets here when its acquisition threw too, so the cause is carried with the guidance.
            throw new FileCredentialException(actor, tokenFailure);
        }

        Uri url = GraphShare.BuildDriveItemContentUrl(sharingUrl, credential?.BaseUrlRoot);
        _logger.LogDebug("files: resolving bytes through Graph /shares as '{Actor}'", actor);

        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (prefer is not null)
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        // Acquiring the token can take a network round trip, so a caller that gave up meanwhile is not sent the request.
        if (route is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        HttpResponseMessage response;

        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (route is not null)
        {
            // No response, so the counter says whether the caller gave up or the request failed on the way.
            string networkReason = ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? AppsTelemetry.FilesDownloadErrorReasons.Cancelled
                : AppsTelemetry.FilesDownloadErrorReasons.Network;
            RecordGraphRequest(route, span, status: null, networkReason, errorCode: null);
            throw;
        }

        int status = (int)response.StatusCode;
        string? errorReason = null;
        string? recordedErrorCode = null;

        try
        {
            // A redirect that left https was still sent, so it's counted too.
            EnsureFinalHopIsHttps(response);

            if (status is 401 or 403)
            {
                // The status is carried rather than collapsed: a 401 means the token itself was rejected and a 403 means the identity lacks the grant, and those have different remedies.
                // Within a 403, an unconsented scope and a file never shared are still indistinguishable, so the service's own text is carried too.
                string? body = await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                string? details = ServiceTextOf(body, sharingUrl, response.RequestMessage?.RequestUri);
                string? errorCode = GraphErrorCodeOf(body);
                errorReason = AppsTelemetry.FilesDownloadErrorReasons.Refused;
                recordedErrorCode = errorCode;

                // Graph redirected the read, and the host it redirected to refused it.
                if (status == 401 && actor == FileActor.AgenticUser && AnsweredByAnotherHost(url, response.RequestMessage?.RequestUri))
                {
                    throw FileAccessException.RedirectRefused(details, errorCode);
                }

                throw new FileAccessException(status, actor, details, errorCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                // An unexpected status here is often diagnosable only from the service message, so Graph's own text is carried as the 401/403 arm does.
                string? body = await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                string? retryAfter = RetryAfterOf(response);
                FileDownloadReason reason = DownloadReasonOf(status, retryAfter);
                errorReason = ErrorReasonTag(reason);
                recordedErrorCode = GraphErrorCodeOf(body);
                throw new FileDownloadException(reason, status, recordedErrorCode, retryAfter, ServiceTextOf(body, sharingUrl, response.RequestMessage?.RequestUri));
            }

            string resolvedContentType = response.Content.Headers.ContentType?.ToString()
                ?? contentType
                ?? "application/octet-stream";

            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            Uri sourceUrl = route == AppsTelemetry.FilesDownloadRoutes.Link
                ? new Uri(url.OriginalString.Replace(GraphShare.EncodeSharingUrl(sharingUrl.OriginalString), "u!redacted", StringComparison.Ordinal))
                : url;

            return new OpenedFileStream(stream, sourceUrl, resolvedContentType, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        finally
        {
            if (route is not null)
            {
                RecordGraphRequest(route, span, status, errorReason, recordedErrorCode);
            }
        }
    }

    /// <summary>
    /// Count one Graph request on an agentic user's turn, and put its tags on the download's span.
    /// <para>The service's error code goes on the span only, because the counter's tags have to stay low-cardinality. Never the URL or a message.</para>
    /// </summary>
    private static void RecordGraphRequest(string route, Activity? span, int? status, string? errorReason, string? errorCode)
    {
        TagList tags = new() { { AppsTelemetry.Tags.FilesDownloadRoute, route } };

        if (status is not null)
        {
            tags.Add(AppsTelemetry.Tags.HttpResponseStatusCode, status);
        }

        if (errorReason is not null)
        {
            tags.Add(AppsTelemetry.Tags.FilesDownloadErrorReason, errorReason);
        }

        foreach (KeyValuePair<string, object?> tag in tags)
        {
            span?.SetTag(tag.Key, tag.Value);
        }

        if (errorCode is not null)
        {
            span?.SetTag(AppsTelemetry.Tags.FilesDownloadErrorCode, errorCode);
        }

        AppsTelemetry.FilesDownloadRequests.Add(1, tags);
    }

    /// <summary>
    /// The service's text from an error body.
    /// Any address on the host of <paramref name="link"/>, the URL the read encoded, or of <paramref name="answeredBy"/>, the URL that answered after any redirect, and any encoded sharing link are replaced by <c>redacted</c>.
    /// </summary>
    private static string? ServiceTextOf(string? body, Uri link, Uri? answeredBy)
    {
        string? text = ExtractServiceError(body);
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            string redacted = EncodedSharingLink.Replace(text, "redacted");

            foreach (Uri url in answeredBy is null ? [link] : new[] { link, answeredBy })
            {
                if (!url.IsAbsoluteUri)
                {
                    continue;
                }

                // The host as a browser's URL parser gives it: lowercase, an international name in punycode, an IPv6 address in brackets.
                string host = url.HostNameType == UriHostNameType.IPv6 ? url.Host : url.IdnHost;

                // A slash may arrive JSON-escaped when the body was too long to parse.
                redacted = Regex.Replace(redacted, @"https?:\\?/\\?/" + Regex.Escape(host) + @"[^\s""<>]*", "redacted", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            }

            return redacted;
        }
        catch (RegexMatchTimeoutException)
        {
            // Text that couldn't be redacted in time is left out, so the error keeps its type and never carries the link.
            return null;
        }
    }

    /// <summary>Whether a response came from a different host or port than the one requested. An unknown final URL counts as the same host.</summary>
    private static bool AnsweredByAnotherHost(Uri requested, Uri? answered)
        => answered is not null && !string.Equals(answered.Authority, requested.Authority, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="url"/> is under <paramref name="serviceUrl"/>: both https, the same origin, and a path starting with the service URL's path.
    /// <para>Both are parsed first, so dot segments are resolved before the comparison and cannot climb out of the service URL's path.</para>
    /// </summary>
    internal static bool IsUnderServiceUrl(Uri? url, Uri? serviceUrl)
    {
        if (url is null || serviceUrl is null || !url.IsAbsoluteUri || !serviceUrl.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(serviceUrl.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || Uri.Compare(url, serviceUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        // Normalizes to exactly one trailing `/` so a path such as `/amer` cannot match `/americas`.
        // Paths are case-sensitive, so only the hex digits of percent escapes such as `%2f` are compared without regard to case.
        string basePath = $"{UpperCaseEscapes(serviceUrl.AbsolutePath).TrimEnd('/')}/";
        return UpperCaseEscapes(url.AbsolutePath).StartsWith(basePath, StringComparison.Ordinal);
    }

    // Upper-cases the two hex digits after each `%`, since a parsed path keeps the case of escapes it does not decode.
    private static string UpperCaseEscapes(string path)
    {
        if (!path.Contains('%', StringComparison.Ordinal))
        {
            return path;
        }

        char[] chars = path.ToCharArray();

        for (int i = 0; i < chars.Length - 2; i++)
        {
            if (chars[i] == '%' && Uri.IsHexDigit(chars[i + 1]) && Uri.IsHexDigit(chars[i + 2]))
            {
                chars[i + 1] = char.ToUpperInvariant(chars[i + 1]);
                chars[i + 2] = char.ToUpperInvariant(chars[i + 2]);
                i += 2;
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// Fetch an inline image's bytes from the Bot API with the turn's Bot API token.
    /// <para>The token is sent only to a URL under <see cref="BotApiCredential.ServiceUrl"/>.</para>
    /// </summary>
    private async Task<OpenedFileStream> OpenInlineImageStreamAsync(
        Uri? url,
        string? contentType,
        BotApiCredential? credential,
        CancellationToken cancellationToken)
    {
        if (url is null)
        {
            throw new InvalidOperationException("cannot download inline image: no content URL is available");
        }

        if (!url.IsAbsoluteUri || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("cannot download inline image: content URL must use https");
        }

        if (credential is null)
        {
            throw new InvalidOperationException("cannot download inline image: no Bot API token is available");
        }

        if (!IsUnderServiceUrl(url, credential.ServiceUrl))
        {
            throw new InvalidOperationException("cannot download inline image: content URL is not under the activity's service URL");
        }

        FileActor actor = credential.Actor;
        string? token = await credential.GetTokenAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException("cannot download inline image: no Bot API token is available");
        }

        _logger.LogDebug("files: reading inline image bytes from the Bot API as '{Actor}'", actor);

        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        EnsureFinalHopIsHttps(response);

        try
        {
            int status = (int)response.StatusCode;

            if (status == 415)
            {
                string? body = await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
                throw new InlineImageTransformationException(status, actor, ExtractServiceError(body), ExtractServiceErrorCode(body));
            }

            if (status is 401 or 403)
            {
                throw new InlineImageAccessException(status, actor, await ReadServiceErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            if (!response.IsSuccessStatusCode)
            {
                string? details = await ReadServiceErrorAsync(response, cancellationToken).ConfigureAwait(false);
                string message = $"failed to download inline image as '{actor}': {status} {response.ReasonPhrase}".Trim();
                throw new HttpRequestException(string.IsNullOrEmpty(details) ? message : $"{message} ({details})");
            }

            string resolvedContentType = response.Content.Headers.ContentType?.ToString()
                ?? contentType
                ?? InlineImage.OctetStream;

            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            return new OpenedFileStream(stream, url, resolvedContentType, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Resolve a Graph token without throwing.
    /// <para>On the expiry path the caller already holds a more precise error, so an acquisition failure must leave it intact rather than surfacing as an unrelated exception.</para>
    /// </summary>
    private async Task<(string? Token, string? Failure, bool UnexpectedActivity)> TryResolveTokenAsync(GraphCredential? credential, bool stopsOnCancel, CancellationToken cancellationToken)
    {
        if (credential is null)
        {
            return (null, null, false);
        }

        try
        {
            // On an agentic user's read, a caller who gives up stops the wait even when the credential ignores the token, as on the bot path.
            Task<string?> pending = credential.GetTokenAsync(cancellationToken);
            string? token = await (stopsOnCancel ? pending.WaitAsync(cancellationToken) : pending).ConfigureAwait(false);
            return (string.IsNullOrEmpty(token) ? null : token, null, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // any acquisition failure degrades to "no token", by design
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogDebug("files: could not acquire a Graph token: {Message}", ex.Message);
            return (null, ex.Message, ex is UnexpectedActivityException);
        }
    }

    /// <summary>
    /// Resolve the bot's app-only SharePoint token for a personal file's download URL, without throwing.
    /// <para>The token is scoped to the URL's origin and acquired in the attachment's tenant, or the conversation's when the attachment has none.
    /// When no token can be acquired, for example because the bot has no service principal in that tenant, this returns why, and the failure when there was one, so the caller can decide whether to send the request.</para>
    /// </summary>
    /// <returns>The token, or why there's none, a message that says more than the reason's default when there is one, and what failed, and the kind of credential behind it when known.</returns>
    private async Task<(string? Token, FileSharePointTokenReason? NoTokenReason, string? NoTokenMessage, string? CredentialKind, Exception? Failure)> TryResolveSharePointTokenAsync(
        Uri url,
        string? tenantId,
        SharePointCredential? credential,
        bool teamsTurn,
        CancellationToken cancellationToken)
    {
        if (credential is null)
        {
            // Teams never sends these: off Teams the sender controls the attachment, and on Teams only an agentic recipient with no agentic app ID gets no credential.
            string detail = teamsTurn ? "agentic recipient has no agentic app ID" : "not from Teams";
            return (null, FileSharePointTokenReason.UnexpectedActivity, FileSharePointTokenException.UnexpectedActivityMessage(detail), Telemetry.AuthCredentialKinds.None, null);
        }

        if (ReferenceEquals(credential, NoSharePointCredential))
        {
            return (null, FileSharePointTokenReason.NoCredential, FileSharePointTokenException.ObsoleteOverloadMessage, Telemetry.AuthCredentialKinds.None, null);
        }

        // The kind waits for the startup credential check, which can be loading a certificate.
        string? kind = await credential.GetKindAsync().WaitAsync(cancellationToken).ConfigureAwait(false);

        // The token provider has already warned that there's no credential for file downloads.
        if (kind == Telemetry.AuthCredentialKinds.None)
        {
            return (null, FileSharePointTokenReason.NoCredential, null, kind, null);
        }

        string? resolvedTenantId = string.IsNullOrEmpty(tenantId) ? credential.ConversationTenantId : tenantId;

        if (string.IsNullOrEmpty(resolvedTenantId))
        {
            _logger.LogDebug("files: no tenantId on the file attachment or the conversation, so no SharePoint token was requested");
            return (null, FileSharePointTokenReason.UnexpectedActivity, FileSharePointTokenException.UnexpectedActivityMessage("no tenant ID"), kind, null);
        }

        if (string.IsNullOrEmpty(tenantId))
        {
            _logger.LogDebug("files: no tenantId on the file attachment; using the conversation tenant '{TenantId}'", resolvedTenantId);
        }

        string scope = url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/.default";

        using Activity? span = AppsTelemetry.Source.StartActivity(AppsTelemetry.Spans.AuthOutbound, ActivityKind.Client);
        span?.SetTag(AppsTelemetry.Tags.AuthFlow, AppsTelemetry.AuthFlows.AppOnly);
        span?.SetTag(AppsTelemetry.Tags.AuthCredentialUse, AppsTelemetry.AuthCredentialUses.SharePoint);
        span?.SetTag(AppsTelemetry.Tags.AuthScope, scope);
        span?.SetTag(AppsTelemetry.Tags.AuthTenantSource, string.IsNullOrEmpty(tenantId) ? AppsTelemetry.AuthTenantSources.Conversation : AppsTelemetry.AuthTenantSources.Attachment);

        if (kind is not null)
        {
            span?.SetTag(AppsTelemetry.Tags.AuthCredentialKind, kind);
        }

        try
        {
            // Some token sources (managed identity) ignore the token, so a caller that gave up isn't held by a stuck request; it finishes and is cached.
            string? token = await credential.GetTokenAsync(scope, resolvedTenantId, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(token))
            {
                span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.None);
                _logger.LogDebug("files: no SharePoint token was returned");
                return (null, FileSharePointTokenReason.CredentialFailed, null, kind, new InvalidOperationException("the token request returned no token"));
            }

            switch (IsSharePointToken(token))
            {
                case null:
                    span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.Failed);
                    FormatException unreadable = new("the SharePoint token couldn't be read, so it couldn't be checked before sending");
                    span.RecordException(unreadable);
                    _logger.LogDebug("files: the SharePoint token couldn't be read, so it isn't sent");
                    return (null, FileSharePointTokenReason.CredentialFailed, null, kind, unreadable);
                case false:
                    span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.None);
                    _logger.LogDebug("files: the download URL isn't on SharePoint or OneDrive, so the token acquired for it isn't sent");
                    return (null, FileSharePointTokenReason.UnexpectedActivity, FileSharePointTokenException.UnexpectedActivityMessage("the download URL isn't on SharePoint or OneDrive"), kind, null);
            }

            span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.Acquired);
            _logger.LogDebug("files: sending an app-only SharePoint token for '{Scope}'", scope);
            return (token, null, null, kind, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Core.Hosting.SharePointClientSecretTokenException ex)
        {
            // Not a failure to get a token: the token provider got only a token issued for a client secret, which SharePoint doesn't support for file downloads, and it warned once already.
            span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.None);
            _logger.LogDebug("files: the SharePoint token was issued for a client secret, so it isn't sent");
            return (null, FileSharePointTokenReason.ClientSecretToken, null, kind, ex);
        }
#pragma warning disable CA1031 // any acquisition failure is returned, and the caller decides whether the request can go without a token
        catch (Exception ex)
#pragma warning restore CA1031
        {
            span?.SetTag(AppsTelemetry.Tags.AuthTokenResult, AppsTelemetry.AuthTokenResults.Failed);

            if (AppsTelemetry.EntraErrorCodeOf(ex) is { } errorCode)
            {
                span?.SetTag(AppsTelemetry.Tags.AuthErrorCode, errorCode);
            }

            span.RecordException(ex);
            _logger.LogDebug("files: could not acquire a SharePoint token: {Message}", ex.Message);
            return (null, FileSharePointTokenReason.CredentialFailed, null, kind, ex);
        }
    }

    /// <summary>The <see cref="AppsTelemetry.Tags.FilesDownloadNoTokenReason"/> value for a reason.</summary>
    // CS8524 is suppressed as in FileException.DescribeActor, so a new reason fails the build here rather than falling into a default arm.
#pragma warning disable CS8524
    private static string NoTokenReasonTag(FileSharePointTokenReason reason) => reason switch
    {
        FileSharePointTokenReason.NoCredential => AppsTelemetry.FilesDownloadNoTokenReasons.NoCredential,
        FileSharePointTokenReason.CredentialFailed => AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed,
        FileSharePointTokenReason.ClientSecretToken => AppsTelemetry.FilesDownloadNoTokenReasons.ClientSecretToken,
        FileSharePointTokenReason.UnexpectedActivity => AppsTelemetry.FilesDownloadNoTokenReasons.UnexpectedActivity,
    };
#pragma warning restore CS8524

    /// <summary>
    /// Whether a token was issued for SharePoint, read from its <c>aud</c> claim without verifying it, or <c>null</c> when the token can't be read.
    /// <para>Entra sets the audience to SharePoint's app ID, alone or followed by <c>/</c> and the host, or to the URL that was requested. A URL counts only on a known SharePoint host,
    /// because Entra also sets URL audiences for other services, such as <c>https://graph.microsoft.com</c>. Not verified, because this only decides whether to send the token, and SharePoint verifies it.</para>
    /// </summary>
    internal static bool? IsSharePointToken(string token)
    {
        string[] parts = token.Split('.');

        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');

            using JsonDocument claims = JsonDocument.Parse(Convert.FromBase64String(payload));

            if (claims.RootElement.ValueKind != JsonValueKind.Object
                || !claims.RootElement.TryGetProperty("aud", out JsonElement audience)
                || audience.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return Core.Hosting.BotTokenProvider.IsSharePointScope(audience.GetString());
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Why a request whose status isn't a success failed, for any status other than a <c>401</c> or <c>403</c> on a download URL or a Graph read.</summary>
    private static FileDownloadReason DownloadReasonOf(int status, string? retryAfter)
    {
        if (status == 404)
        {
            return FileDownloadReason.NotFound;
        }

        // A 503 with Retry-After asks the caller to back off, as a 429 does. Without it, it's an outage.
        if (status == 429 || (status == 503 && retryAfter is not null))
        {
            return FileDownloadReason.Throttled;
        }

        return FileDownloadReason.Failed;
    }

    /// <summary>The <see cref="AppsTelemetry.Tags.FilesDownloadErrorReason"/> value for a reason.</summary>
#pragma warning disable CS8524
    private static string ErrorReasonTag(FileDownloadReason reason) => reason switch
    {
        FileDownloadReason.NotFound => AppsTelemetry.FilesDownloadErrorReasons.NotFound,
        FileDownloadReason.Throttled => AppsTelemetry.FilesDownloadErrorReasons.Throttled,
        FileDownloadReason.Failed => AppsTelemetry.FilesDownloadErrorReasons.Failed,
    };

    /// <summary>The <see cref="AppsTelemetry.Tags.FilesDownloadUrlExpired"/> value for a URL's expiry.</summary>
    private static string UrlExpiredTag(UrlExpiry expiry) => expiry switch
    {
        UrlExpiry.Expired => AppsTelemetry.FilesDownloadUrlExpiry.Expired,
        UrlExpiry.Fresh => AppsTelemetry.FilesDownloadUrlExpiry.Fresh,
        UrlExpiry.Unknown => AppsTelemetry.FilesDownloadUrlExpiry.Unknown,
    };
#pragma warning restore CS8524

    /// <summary>Whether a download URL is pre-authorized, read from its query. Only this is recorded, never the URL.</summary>
    internal static bool IsPreAuthorizedUrl(Uri url)
    {
        // Only the one `?` that starts the query is removed, as the other SDKs read it.
        foreach (string pair in (url.Query.StartsWith('?') ? url.Query[1..] : url.Query).Split('&'))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string key = equals < 0 ? pair : pair[..equals];

            if (string.Equals(Uri.UnescapeDataString(key.Replace('+', ' ')), PreAuthorizedParameter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Refuse a response whose final hop left HTTPS.
    /// <para>Storage answers with a 302 to the host actually holding the bytes, so redirects have to be followed. They must not be followed <em>down</em> to plaintext: an <c>https</c> to <c>http</c> hop would put the file on the wire in the clear.</para>
    /// <para>Checked after the fact rather than by disabling <see cref="HttpClientHandler.AllowAutoRedirect"/>, because the downloader is handed an <see cref="HttpClient"/> it does not own and cannot reconfigure. Paired with <see cref="HttpCompletionOption.ResponseHeadersRead"/> this still runs before the body is read, so the file's bytes never cross the downgraded hop.</para>
    /// <para>The registered client follows redirects through <see cref="FileRedirectHandler"/>, which refuses the downgrade before the hop is sent and keeps <c>Authorization</c> only on the original scheme, host, and port. This check covers a client registered without it.</para>
    /// </summary>
    private static void EnsureFinalHopIsHttps(HttpResponseMessage response)
    {
        Uri? finalUri = response.RequestMessage?.RequestUri;

        if (finalUri is not null && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            response.Dispose();
            throw new InvalidOperationException(
                $"cannot download file: a redirect destination must use https, got '{finalUri.Scheme}://{finalUri.Host}'. The file's bytes would cross that hop in the clear.");
        }
    }

    private async Task<string?> ReadServiceErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => ExtractServiceError(await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false));

    /// <summary>Whether a response's content type is JSON. Only then is an error body read for its code.</summary>
    private static bool IsJsonContentType(MediaTypeHeaderValue? contentType)
        => contentType is not null && JsonContentType.IsMatch(contentType.ToString());

    /// <summary>The <c>Retry-After</c> header's value as sent, or <c>null</c> when it's absent or blank.</summary>
    private static string? RetryAfterOf(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("Retry-After", out HeaderStringValues values))
        {
            return null;
        }

        string value = values.ToString().Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>Read up to <see cref="ErrorBodyLimit"/> bytes of an error body, or <c>null</c> when it cannot be read within <see cref="ErrorBodyTimeout"/>.</summary>
    private async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // HttpClient.Timeout ends when the headers arrive, since the response is read with ResponseHeadersRead, so the body needs its own deadline.
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ErrorBodyTimeout);

        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            byte[] buffer = new byte[ErrorBodyLimit];
            int read = 0;

            while (read < buffer.Length)
            {
                int chunk = await body.ReadAsync(buffer.AsMemory(read, buffer.Length - read), deadline.Token).ConfigureAwait(false);

                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // diagnostics must never mask the error being raised
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Pull the human-readable part out of a Graph error envelope, falling back to the raw text.
    /// <para>Graph replies <c>{ "error": { "code", "message" } }</c>, but a 401 can also come from the edge as HTML, so this must not assume JSON.
    /// Bounded because it runs on a stream the SDK does not size, and lands in an exception message.</para>
    /// </summary>
    private static string? ExtractServiceError(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        try
        {
            using JsonDocument envelope = JsonDocument.Parse(raw);

            if (envelope.RootElement.ValueKind == JsonValueKind.Object
                && envelope.RootElement.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.Object)
            {
                string?[] parts =
                [
                    error.TryGetProperty("code", out JsonElement code) ? code.ToString() : null,
                    error.TryGetProperty("message", out JsonElement message) ? message.ToString() : null,
                ];

                string joined = string.Join(": ", parts.Where(p => !string.IsNullOrEmpty(p)));

                if (!string.IsNullOrEmpty(joined))
                {
                    return Truncate(joined);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON. The raw text is still better than nothing.
        }

        return Truncate(raw);
    }

    /// <summary>The <c>error.code</c> of a Graph read's error body, kept only when it's shaped like a code, so the exception, its message, the span and the fallback warning never carry service text through it.</summary>
    private static string? GraphErrorCodeOf(string? body)
    {
        string? code = ExtractServiceErrorCode(body);
        return code is not null && ServiceErrorCodeShape.IsMatch(code) ? code : null;
    }

    /// <summary>The <c>error.code</c> from a JSON error envelope, or <c>null</c> when the body is not one.</summary>
    private static string? ExtractServiceErrorCode(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        try
        {
            using JsonDocument envelope = JsonDocument.Parse(raw);

            if (envelope.RootElement.ValueKind == JsonValueKind.Object
                && envelope.RootElement.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out JsonElement code)
                && code.ValueKind == JsonValueKind.String)
            {
                string? trimmed = code.GetString()?.Trim();
                return string.IsNullOrEmpty(trimmed) ? null : trimmed;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? Truncate(string text)
    {
        string collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (collapsed.Length == 0)
        {
            return null;
        }

        return collapsed.Length > ErrorBodyLimit ? $"{collapsed[..ErrorBodyLimit]}..." : collapsed;
    }

    /// <summary>
    /// The permissions a token carries, as a flat list, or <c>null</c> when the token is not a decodable JWT.
    /// <para>An app-only token lists application permissions in <c>roles</c>; a delegated or agentic-user token lists scopes in <c>scp</c>, space-delimited and absent entirely when there are none. <c>null</c> and an empty list mean different things and both callers depend on the difference: undecodable is "cannot tell", empty is "decoded, and there is nothing there".</para>
    /// </summary>
    private static List<string>? PermissionsOf(string token)
    {
        try
        {
            string[] segments = token.Split('.');

            if (segments.Length < 2 || segments[1].Length == 0)
            {
                return null;
            }

            using JsonDocument claims = JsonDocument.Parse(DecodeBase64Url(segments[1]));

            if (claims.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            List<string> permissions = [];

            if (claims.RootElement.TryGetProperty("roles", out JsonElement roles) && roles.ValueKind == JsonValueKind.Array)
            {
                permissions.AddRange(roles.EnumerateArray()
                    .Where(r => r.ValueKind == JsonValueKind.String)
                    .Select(r => r.GetString()!));
            }

            if (claims.RootElement.TryGetProperty("scp", out JsonElement scp) && scp.ValueKind == JsonValueKind.String)
            {
                permissions.AddRange(scp.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }

            return permissions;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Decode a base64url segment. Written out longhand because <c>System.Buffers.Text.Base64Url</c> exists only on net10.0 and later while this package also targets net8.0.
    /// <para>Accepts the standard alphabet too, and missing padding. Throws <see cref="FormatException"/> on any other character.</para>
    /// </summary>
    internal static byte[] DecodeBase64Url(string segment)
    {
        string padded = segment.Replace('-', '+').Replace('_', '/');

        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '='));
    }

    /// <summary>
    /// Detect a credential that cannot reach a drive item, before spending a request to find out.
    /// <para>Real Graph answers such a token with a <c>401 generalException</c> or a <c>403</c>, indistinguishable on the wire from a genuine denial but fixed in the identity's consented permissions rather than in file sharing.</para>
    /// <para>The predicate is "carries no file-capable permission", not "carries none at all". Emptiness was sufficient while the app rung was the concern, because an app registration with no Graph permissions really does return <c>roles: []</c>. It is not sufficient for an Agentic User under <c>.default</c>, where a blueprint consented to unrelated scopes such as <c>Mail.Send</c> returns a populated <c>scp</c> that passes an emptiness check and then fails late as an ambiguous 403.</para>
    /// <para>Any <c>Files.*</c> or <c>Sites.*</c> permission is admitted, deliberately generously. <c>Sites.Selected</c> is a known false positive: it begins with <c>Sites.</c> but grants nothing until an admin allowlists specific sites. A false positive degrades to the previous behaviour of calling Graph and reporting what it says, which is the safe direction to be wrong in.</para>
    /// <para>Fails open on an undecodable token, which proceeds to the call rather than blocking a fetch that might have worked.</para>
    /// </summary>
    private static bool CarriesNoGraphPermissions(string token)
    {
        IReadOnlyList<string>? permissions = PermissionsOf(token);

        return permissions is not null
            && !permissions.Any(p =>
                p.StartsWith("Files.", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("Sites.", StringComparison.OrdinalIgnoreCase));
    }

}
