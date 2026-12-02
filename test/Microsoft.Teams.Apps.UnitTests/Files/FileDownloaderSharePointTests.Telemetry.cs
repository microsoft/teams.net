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
    /// The SDK builds its credential with the kind <c>none</c>. An agentic turn has no credential at all.
    /// </summary>
    [Theory]
    [InlineData(true, AppsTelemetry.FilesDownloadNoTokenReasons.NoCredential)]
    [InlineData(false, AppsTelemetry.FilesDownloadNoTokenReasons.AgenticIdentity)]
    public async Task RecordsWhyThereWasNoToken_WhenTheBotHasNoCredentialSharePointAccepts_OrTheTurnIsAgentic(bool credentialOfKindNone, string noTokenReason)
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

    /// <summary>
    /// An agentic user's turn reads the file through Graph. The bot's SharePoint token is never requested, the Graph read is the only request, and nothing is recorded as a download URL request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordsAnAgenticUsersTurn_WhichReadsThroughGraph(bool hasDownloadUrl)
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        RecordingHandler handler = new();
        List<(string Scope, string TenantId)> calls = [];
        GraphCredential agenticUser = new(FileActor.AgenticUser, _ => Task.FromResult<string?>("not-a-real-graph-token"));

        await using OpenedFileStream opened = await new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            hasDownloadUrl ? DownloadUrl : null,
            new Uri("https://contoso.sharepoint.com/personal/a/Documents/report.pdf"),
            contentType: null,
            priorFetchSucceeded: false,
            agenticUser,
            AttachmentStyle.File,
            botApiCredential: null,
            CredentialOfKind(Certificate, calls: calls),
            FileTenant,
            teamsTurn: true,
            CancellationToken.None);

        Assert.Empty(calls);
        Assert.Empty(capture.AuthOutbound());
        Assert.Contains("/shares/", Assert.Single(handler.Calls).Url!.OriginalString, StringComparison.Ordinal);
        Assert.Empty(capture.FilesDownload());
        Assert.Empty(requests.Measurements);
    }

    [Fact]
    public async Task RecordsNoTenant_WhenNeitherTheAttachmentNorTheConversationHasOne()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), CredentialOfKind(Certificate, calls: calls), tenantId: null, PreAuthorizedUrl);

        Assert.Empty(calls);
        Assert.Empty(capture.AuthOutbound());
        Dictionary<string, object?> expected = DownloadTags(AppsTelemetry.FilesDownloadTokens.NotSent, AppsTelemetry.FilesDownloadNoTokenReasons.NoTenant, preAuthorized: true);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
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
