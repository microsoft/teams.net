// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Microsoft.Teams.Core.Schema;
using Moq;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// A personal file's download URL is sent the bot's app-only SharePoint token, scoped to the URL's origin and acquired in the attachment's tenant.
/// Without a token, only a pre-authorized URL is sent.
/// <para>The assembly runs its tests one at a time, so a span or metric capture here sees only its own test's telemetry.</para>
/// </summary>
public partial class FileDownloaderSharePointTests
{
    private static readonly Uri DownloadUrl = new("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1");
    private const string Scope = "https://contoso.sharepoint.com/.default";
    /// <summary>A token for SharePoint: its `aud` is SharePoint's app ID. Only the payload is read.</summary>
    internal const string SpToken = "eyJhbGciOiJSUzI1NiJ9.eyJhdWQiOiIwMDAwMDAwMy0wMDAwLTBmZjEtY2UwMC0wMDAwMDAwMDAwMDAifQ.sig";
    private const string Sent = "Bearer " + SpToken;

    /// <summary>Records every request the dispatcher makes, so the number of requests and the header each one carried are observable.</summary>
    private sealed class RecordingHandler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(Uri? Url, string? Authorization)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri, request.Headers.Authorization?.ToString()));

            HttpResponseMessage response = new(status);

            if (status == HttpStatusCode.OK)
            {
                response.Content = new StringContent("bytes", Encoding.UTF8, "application/pdf");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class RecordingLogger : ILogger<FileDownloader>
    {
        public List<string> DebugMessages { get; } = [];

        public List<string> WarningMessages { get; } = [];

        /// <summary>Every message at every level, followed by its exception's text when it has one.</summary>
        public List<string> AllMessages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            AllMessages.Add(exception is null ? formatter(state, exception) : $"{formatter(state, exception)} {exception}");

            if (logLevel == LogLevel.Debug)
            {
                DebugMessages.Add(formatter(state, exception));
            }
            else if (logLevel == LogLevel.Warning)
            {
                WarningMessages.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>
    /// Subscribes to spans emitted on the <see cref="TeamsBotApplicationTelemetry.ActivitySourceName"/>
    /// source for the lifetime of the instance. Mirrors the helper used in <c>OAuthFlowTelemetryTests</c>.
    /// </summary>
    private sealed class SpanCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        public List<Activity> Stopped { get; } = [];

        public SpanCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = src => src.Name == TeamsBotApplicationTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    lock (Stopped) { Stopped.Add(a); }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>The <c>auth.outbound</c> spans only.</summary>
        public List<Activity> AuthOutbound() => Named(AppsTelemetry.Spans.AuthOutbound);

        /// <summary>The <c>files.download</c> spans only.</summary>
        public List<Activity> FilesDownload() => Named(AppsTelemetry.Spans.FilesDownload);

        private List<Activity> Named(string name)
        {
            lock (Stopped)
            {
                return Stopped.Where(a => a.OperationName == name).ToList();
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    private static SharePointCredential Credential(string? token = SpToken, string? conversationTenantId = null, List<(string Scope, string TenantId)>? calls = null)
        => new(
            (scope, tenantId, _) =>
            {
                calls?.Add((scope, tenantId));
                return Task.FromResult(token);
            },
            conversationTenantId);

    private static Task<OpenedFileStream> OpenAsync(
        HttpMessageHandler handler,
        SharePointCredential? sharePointCredential,
        string? tenantId,
        Uri? downloadUrl = null,
        ILogger<FileDownloader>? logger = null,
        GraphCredential? graphCredential = null,
        CancellationToken cancellationToken = default,
        TimeSpan? errorBodyTimeout = null,
        bool teamsTurn = true)
        => new FileDownloader(new HttpClient(handler), logger) { ErrorBodyTimeout = errorBodyTimeout ?? TimeSpan.FromSeconds(5) }.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            downloadUrl ?? DownloadUrl,
            contentUrl: null,
            contentType: null,
            priorFetchSucceeded: false,
            graphCredential,
            AttachmentStyle.File,
            botApiCredential: null,
            sharePointCredential,
            tenantId,
            teamsTurn,
            cancellationToken);

    /// <summary>The SharePoint options the SDK binds for a bot with a certificate, as <see cref="BotTokenProvider"/> reads them.</summary>
    private sealed class CertificateOptions : IOptionsMonitor<MicrosoftIdentityApplicationOptions>
    {
        public MicrosoftIdentityApplicationOptions CurrentValue => Get(null);

        public MicrosoftIdentityApplicationOptions Get(string? name) => name == "AzureAd.SharePoint"
            ? new()
            {
                ClientId = "6c2b8a1e-3f4d-4b7a-9e1c-2d5f8a7b6c01",
                ClientCredentials = [new CredentialDescription { SourceType = CredentialSource.Path, CertificateDiskPath = "not-a-real-certificate.pfx" }],
            }
            : new();

        public IDisposable? OnChange(Action<MicrosoftIdentityApplicationOptions, string?> listener) => null;
    }

    [Fact]
    public async Task SendsTheBotsAppOnlyToken_ScopedToTheUrlsOrigin_InTheAttachmentsTenant()
    {
        RecordingHandler handler = new();
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(conversationTenantId: "conversation-tenant", calls: calls), "file-tenant");

        Assert.Equal((Scope, "file-tenant"), Assert.Single(calls));
        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(DownloadUrl, url);
        Assert.Equal(Sent, authorization);
    }

    [Fact]
    public async Task NeitherRequestsATokenNorSendsAnything_WhenABotTurnsFileHasNoDownloadUrl()
    {
        // A bot turn reads a file only from its download URL. A file with only a contentUrl isn't read through Graph instead.
        RecordingHandler handler = new();
        List<(string Scope, string TenantId)> calls = [];
        int graphTokens = 0;

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new FileDownloader(new HttpClient(handler)).OpenIncomingFileStreamAsync(
                ConversationType.Personal,
                downloadUrl: null,
                new Uri("https://contoso.sharepoint.com/personal/a/Documents/report.pdf"),
                contentType: null,
                priorFetchSucceeded: false,
                new GraphCredential(FileActor.App, _ =>
                {
                    graphTokens++;
                    return Task.FromResult<string?>("not-a-real-graph-token");
                }),
                AttachmentStyle.File,
                botApiCredential: null,
                Credential(calls: calls),
                "file-tenant",
                teamsTurn: true,
                CancellationToken.None));

        Assert.Equal("cannot download personal file: no download URL is available", error.Message);
        Assert.Empty(calls);
        Assert.Equal(0, graphTokens);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("https://Contoso.SharePoint.com:443/personal/a/file.txt", "https://contoso.sharepoint.com/.default")]
    [InlineData("https://contoso.sharepoint.com:8443/personal/a/file.txt", "https://contoso.sharepoint.com:8443/.default")]
    public async Task ScopesTheTokenToTheUrlsOrigin(string downloadUrl, string scope)
    {
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), Credential(calls: calls), "file-tenant", new Uri(downloadUrl));

        Assert.Equal((scope, "file-tenant"), Assert.Single(calls));
    }

    [Fact]
    public async Task RecordsTheAcquisitionAsAnAppOnlyAuthOutboundClientSpan()
    {
        using SpanCapture capture = new();

        await using OpenedFileStream opened = await OpenAsync(new RecordingHandler(), Credential(), "file-tenant");

        Activity span = Assert.Single(capture.AuthOutbound());
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal(AppsTelemetry.AuthFlows.AppOnly, span.GetTagItem(AppsTelemetry.Tags.AuthFlow));
        Assert.Equal(Scope, span.GetTagItem(AppsTelemetry.Tags.AuthScope));
        Assert.DoesNotContain(span.Events, e => e.Name == "exception");
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task UsesTheConversationTenant_WhenTheAttachmentHasNone(string? tenantId)
    {
        RecordingHandler handler = new();
        RecordingLogger logger = new();
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(conversationTenantId: "conversation-tenant", calls: calls), tenantId);

        Assert.Equal((Scope, "conversation-tenant"), Assert.Single(calls));
        Assert.Equal(Sent, Assert.Single(handler.Calls).Authorization);
    }

    [Fact]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_WhenNoTenantIsKnown()
    {
        using SpanCapture capture = new();
        RecordingHandler handler = new();
        RecordingLogger logger = new();
        List<(string Scope, string TenantId)> calls = [];

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(calls: calls), tenantId: null, PreAuthorizedUrl, logger);

        Assert.Empty(calls);
        Assert.Empty(capture.AuthOutbound());
        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(PreAuthorizedUrl, url);
        Assert.Null(authorization);
        Assert.Equal(AppsTelemetry.FilesDownloadNoTokenReasons.NoTenant, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadNoTokenReason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_WhenAcquisitionFails(bool timesOut)
    {
        // As it does for a bot with no service principal in the tenant.
        // A timed-out acquisition can throw a TaskCanceledException though the caller did not cancel, so it counts as a failed token request too.
        using SpanCapture capture = new();
        RecordingHandler handler = new();
        RecordingLogger logger = new();
        Exception failure = timesOut
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.")
            : new InvalidOperationException("AADSTS7000229: The client application is missing service principal in the tenant.");
        SharePointCredential credential = new((_, _, _) => Task.FromException<string?>(failure));

        await using OpenedFileStream opened = await OpenAsync(handler, credential, "file-tenant", PreAuthorizedUrl, logger);

        Assert.Equal(PreAuthorizedUrl, opened.SourceUrl);
        Assert.Null(Assert.Single(handler.Calls).Authorization);
        Assert.Equal(AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadNoTokenReason));
        // The token provider warns once, so a bot with a broken credential doesn't warn on every file.
        Assert.Empty(logger.WarningMessages);
        Activity span = Assert.Single(capture.AuthOutbound());
        Assert.Contains(span.Events, e => e.Name == "exception");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_WhenTheProviderReturnsNone(string? token)
    {
        using SpanCapture capture = new();
        RecordingHandler handler = new();

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(token), "file-tenant", PreAuthorizedUrl);

        Assert.Null(Assert.Single(handler.Calls).Authorization);
        Assert.Equal(AppsTelemetry.FilesDownloadNoTokenReasons.CredentialFailed, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadNoTokenReason));
    }

    [Fact]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_WhenItsParameterIsInAnotherCase()
    {
        using SpanCapture capture = new();
        using DownloadRequests requests = new();
        RecordingHandler handler = new();
        Uri url = new($"{DownloadUrl.AbsoluteUri}&TempAuth=not-a-real-tempauth");

        await using OpenedFileStream opened = await OpenAsync(handler, sharePointCredential: null, "file-tenant", url);

        (Uri? sent, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(url, sent);
        Assert.Null(authorization);
        Dictionary<string, object?> expected = DownloadTags(
            AppsTelemetry.FilesDownloadTokens.NotSent,
            AppsTelemetry.FilesDownloadNoTokenReasons.AgenticIdentity,
            Telemetry.AuthCredentialKinds.None,
            preAuthorized: true);
        Assert.Equal(expected, TagsOf(Assert.Single(capture.FilesDownload())));
        Assert.Equal(expected, requests.SingleRequest());
    }

    /// <summary>
    /// Without a SharePoint token, a download URL that isn't pre-authorized isn't sent, because SharePoint would reject it with a 401 that doesn't say why.
    /// The error says why there's no token instead. It's a <see cref="FileException"/>, not a <see cref="FileUrlExpiredException"/>, because sending the file again won't help.
    /// </summary>
    [Theory]
    [InlineData("an agentic turn", FileSharePointTokenReason.AgenticIdentity)]
    [InlineData("no credential for file downloads", FileSharePointTokenReason.NoCredential)]
    [InlineData("no tenant", FileSharePointTokenReason.NoTenant)]
    [InlineData("a failed token request", FileSharePointTokenReason.CredentialFailed)]
    [InlineData("no token returned", FileSharePointTokenReason.CredentialFailed)]
    [InlineData("only a client secret's token", FileSharePointTokenReason.ClientSecretToken)]
    public async Task StopsTheDownload_WithoutARequest_WhenThereIsNoToken_AndTheUrlIsNotPreAuthorized(string noToken, FileSharePointTokenReason reason)
    {
        RecordingHandler handler = new();
        Exception failure = noToken == "only a client secret's token"
            ? new SharePointClientSecretTokenException()
            : new InvalidOperationException("AADSTS7000229: The client application is missing service principal in the tenant.");
        (SharePointCredential? credential, string? tenantId) = noToken switch
        {
            "an agentic turn" => ((SharePointCredential?)null, "file-tenant"),
            "no credential for file downloads" => (CredentialOfKind(Telemetry.AuthCredentialKinds.None), "file-tenant"),
            "no tenant" => (Credential(), null),
            "a failed token request" or "only a client secret's token" => (new SharePointCredential((_, _, _) => Task.FromException<string?>(failure)), "file-tenant"),
            _ => (Credential(token: null), "file-tenant"),
        };

        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => OpenAsync(handler, credential, tenantId));

        Assert.Empty(handler.Calls);
        Assert.Equal(reason, error.Reason);
        Assert.Same(noToken is "a failed token request" or "only a client secret's token" ? failure : null, error.InnerException);
        Assert.Contains("no request was sent", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(DownloadUrl.Host, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("file-tenant", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsTheDownload_WithAFileException_AndNoRequest_OffTeams()
    {
        using SpanCapture capture = new();
        RecordingHandler handler = new();

        // Not a problem with the bot's credential, so it's the base exception rather than FileSharePointTokenException.
        FileException error = await Assert.ThrowsAsync<FileException>(() => OpenAsync(handler, sharePointCredential: null, "file-tenant", teamsTurn: false));

        Assert.Equal(typeof(FileException), error.GetType());
        Assert.Empty(handler.Calls);
        Assert.Contains("the turn isn't from Teams", error.Message, StringComparison.Ordinal);
        System.Diagnostics.Activity download = Assert.Single(capture.FilesDownload());
        Assert.Equal(AppsTelemetry.FilesDownloadNoTokenReasons.NotTeams, download.GetTagItem(AppsTelemetry.Tags.FilesDownloadNoTokenReason));
        Assert.Equal(AppsTelemetry.FilesDownloadTokens.NotSent, download.GetTagItem(AppsTelemetry.Tags.FilesDownloadToken));
    }

    [Fact]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_OffTeams()
    {
        RecordingHandler handler = new();

        await using OpenedFileStream opened = await OpenAsync(handler, sharePointCredential: null, "file-tenant", PreAuthorizedUrl, teamsTurn: false);

        Assert.Null(Assert.Single(handler.Calls).Authorization);
    }

    /// <summary>A token whose audience isn't SharePoint, as one for a download URL on another host would be, is never sent, and the download stops before any request.</summary>
    [Fact]
    public async Task StopsTheDownload_WithoutARequest_WhenTheTokenIsntForSharePoint()
    {
        using SpanCapture capture = new();
        RecordingHandler handler = new();
        string graphToken = Jwt("https://graph.microsoft.com");

        // Not a problem with the bot's credential, so it's the base exception rather than FileSharePointTokenException.
        FileException error = await Assert.ThrowsAsync<FileException>(
            () => OpenAsync(handler, Credential(graphToken), "file-tenant", new Uri("https://graph.microsoft.com/v1.0/me/drive/root/content")));

        Assert.Empty(handler.Calls);
        Assert.Null(error.InnerException);
        Assert.Contains("isn't on SharePoint or OneDrive", error.Message, StringComparison.Ordinal);
        Assert.Equal(AppsTelemetry.AuthTokenResults.None, Assert.Single(capture.AuthOutbound()).GetTagItem(AppsTelemetry.Tags.AuthTokenResult));
        Assert.Equal(AppsTelemetry.FilesDownloadNoTokenReasons.NotSharePoint, Assert.Single(capture.FilesDownload()).GetTagItem(AppsTelemetry.Tags.FilesDownloadNoTokenReason));
    }

    [Fact]
    public async Task SendsAPreAuthorizedUrlWithoutAToken_WhenTheTokenIsntForSharePoint()
    {
        RecordingHandler handler = new();

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(Jwt("https://graph.microsoft.com")), "file-tenant", PreAuthorizedUrl);

        Assert.Null(Assert.Single(handler.Calls).Authorization);
    }

    /// <summary>SharePoint tokens carry its app ID as the audience, alone or with the host, or the SharePoint URL that was requested, in any case.</summary>
    [Theory]
    [InlineData("00000003-0000-0FF1-CE00-000000000000")]
    [InlineData("00000003-0000-0ff1-ce00-000000000000/contoso.sharepoint.com@file-tenant")]
    [InlineData("https://contoso.sharepoint.com")]
    [InlineData("https://CONTOSO.sharepoint.com/")]
    public async Task SendsTheToken_WhenItsAudienceIsSharePoint(string audience)
    {
        RecordingHandler handler = new();
        string token = Jwt(audience);

        await using OpenedFileStream opened = await OpenAsync(handler, Credential(token), "file-tenant");

        Assert.Equal($"Bearer {token}", Assert.Single(handler.Calls).Authorization);
    }

    /// <summary>A token that can't be read can't be checked, so it isn't sent, and the download fails as a credential failure that says why.</summary>
    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("a.!!!.c")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.sig")]
    public async Task StopsTheDownload_AsACredentialFailure_WhenTheTokenCantBeRead(string token)
    {
        using SpanCapture capture = new();
        RecordingHandler handler = new();

        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => OpenAsync(handler, Credential(token), "file-tenant"));

        Assert.Empty(handler.Calls);
        Assert.Equal(FileSharePointTokenReason.CredentialFailed, error.Reason);
        Assert.IsType<FormatException>(error.InnerException);
        Activity span = Assert.Single(capture.AuthOutbound());
        Assert.Equal(AppsTelemetry.AuthTokenResults.Failed, span.GetTagItem(AppsTelemetry.Tags.AuthTokenResult));
        Assert.Contains(span.Events, e => e.Name == "exception");
    }

    /// <summary>A JWT with the given audience. Only the payload is read.</summary>
    private static string Jwt(string audience)
        => $"eyJhbGciOiJSUzI1NiJ9.{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{{\"aud\":\"{audience}\"}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.sig";

    /// <summary>
    /// Each download that has no token logs at debug, and the token provider warns once for all of them.
    /// Developer code calling <see cref="BotTokenProvider.GetSharePointTokenAsync"/> gets the error itself, so it isn't warned about.
    /// </summary>
    [Fact]
    public async Task TheTokenProviderWarnsOnce_WhenDownloadsKeepFailingToGetAToken()
    {
        Mock<IAuthorizationHeaderProvider> header = new();
        header
            .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not-a-real-failure"));
        RecordingLogger providerLogger = new();
        BotTokenProvider provider = new(header.Object, "AzureAd")
        {
            ApplicationOptions = new CertificateOptions(),
            Logger = providerLogger,
        };
        SharePointCredential credential = new((scope, tenantId, ct) => provider.GetSharePointTokenForDownloadAsync(scope, tenantId, ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenAsync(Scope, "file-tenant"));
        Assert.Empty(providerLogger.WarningMessages);

        RecordingHandler handler = new();
        RecordingLogger logger = new();
        await using OpenedFileStream first = await OpenAsync(handler, credential, "file-tenant", PreAuthorizedUrl, logger);
        FileSharePointTokenException stopped = await Assert.ThrowsAsync<FileSharePointTokenException>(() => OpenAsync(handler, credential, "file-tenant", logger: logger));

        Assert.Equal(FileSharePointTokenReason.CredentialFailed, stopped.Reason);
        (Uri? url, string? authorization) = Assert.Single(handler.Calls);
        Assert.Equal(PreAuthorizedUrl, url);
        Assert.Null(authorization);
        Assert.Equal("not-a-real-failure", stopped.InnerException?.Message);
        Assert.Empty(logger.WarningMessages);
        Assert.Equal(
            ["A file download couldn't get a SharePoint token with the certificate from AzureAd:ClientCredentials:0. Without one, only pre-authorized download URLs are fetched, and other downloads fail: not-a-real-failure"],
            providerLogger.WarningMessages);
    }

    /// <summary>
    /// With Microsoft.Identity.Web and MSAL: a certificate whose key isn't RSA is skipped, so a download fails as a credential failure,
    /// without a request, and the warning gives the startup check's reason rather than MSAL's.
    /// </summary>
    [Fact]
    public async Task FailsAsACredentialFailure_WithTheStartupChecksReason_WhenTheOnlyCertificateIsNotRsa()
    {
        string folder = Directory.CreateTempSubdirectory("zz-teams-sdk-").FullName;

        try
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using X509Certificate2 certificate = new CertificateRequest("CN=zz-teams-sdk-test-ec", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            string path = Path.Combine(folder, "bot.pfx");
            await File.WriteAllBytesAsync(path, certificate.Export(X509ContentType.Pfx));

            ServiceCollection services = new();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
                ["AzureAd:ClientId"] = "6c2b8a1e-3f4d-4b7a-9e1c-2d5f8a7b6c01",
                ["AzureAd:TenantId"] = "0d9f3a2b-1c4e-4f6a-8b7d-5e2c1a9f3b02",
                ["AzureAd:ClientCredentials:0:SourceType"] = "ClientSecret",
                ["AzureAd:ClientCredentials:0:ClientSecret"] = "not-a-real-secret",
                ["AzureAd:ClientCredentials:1:SourceType"] = "Path",
                ["AzureAd:ClientCredentials:1:CertificateDiskPath"] = path,
            }).Build());
            services.AddLogging();
            services.AddConversationClient();
            await using ServiceProvider container = services.BuildServiceProvider();

            RecordingLogger providerLogger = new();
            BotTokenProvider provider = new(container.GetRequiredService<IAuthorizationHeaderProvider>(), "AzureAd")
            {
                ApplicationOptions = container.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>(),
                Logger = providerLogger,
                CredentialCheck = container.GetKeyedService<CredentialCheck>("AzureAd"),
            };
            SharePointCredential credential = new((scope, tenantId, ct) => provider.GetSharePointTokenForDownloadAsync(scope, tenantId, ct));
            RecordingHandler handler = new();

            FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => OpenAsync(handler, credential, "file-tenant"));

            Assert.Equal(FileSharePointTokenReason.CredentialFailed, error.Reason);
            Assert.Empty(handler.Calls);
            Assert.IsType<ArgumentException>(error.InnerException);
            Assert.Equal(
                [$"A file download couldn't get a SharePoint token with the certificate from AzureAd:ClientCredentials:1. Without one, only pre-authorized download URLs are fetched, and other downloads fail: Couldn't load the certificate from AzureAd:ClientCredentials:1: {PathCertificateLoader.NotRsaMessage}"],
                providerLogger.WarningMessages);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A caller that gave up while the token was requested gets a cancellation, whether or not a token came back, and no request is sent.</summary>
    [Theory]
    [InlineData(SpToken)]
    [InlineData(null)]
    public async Task DoesNotSendTheRequest_WhenTheCallerCancelsWhileTheTokenIsAcquired(string? token)
    {
        RecordingHandler handler = new();
        using CancellationTokenSource cts = new();
        SharePointCredential credential = new((_, _, _) =>
        {
            cts.Cancel();
            return Task.FromResult(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(handler, credential, "file-tenant", cancellationToken: cts.Token));

        Assert.Empty(handler.Calls);
    }

    /// <summary>A caller that cancels isn't held by a token request that ignores the cancellation and never completes, and no request is sent.</summary>
    [Fact]
    public async Task ReturnsPromptly_WhenTheCallerCancelsWhileTheTokenRequestIsStuck()
    {
        RecordingHandler handler = new();
        using CancellationTokenSource cts = new();
        SharePointCredential credential = new((_, _, _) => new TaskCompletionSource<string?>().Task);

        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(handler, credential, "file-tenant", cancellationToken: cts.Token));

        Assert.Empty(handler.Calls);
    }

    /// <summary>A token request that stops because the caller cancelled is a cancellation, not a <see cref="FileSharePointTokenException"/>.</summary>
    [Fact]
    public async Task LetsTheCancellationThrough_WhenTheTokenRequestStopsBecauseTheCallerCancelled()
    {
        RecordingHandler handler = new();
        using CancellationTokenSource cts = new();
        SharePointCredential credential = new((_, _, cancellationToken) =>
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(SpToken);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenAsync(handler, credential, "file-tenant", cancellationToken: cts.Token));

        Assert.Empty(handler.Calls);
    }

    /// <summary>The credential's kind can wait on the startup credential check, so a caller that cancels while it waits isn't held until the check ends.</summary>
    [Fact]
    public async Task LetsTheCancellationThrough_WhileTheCredentialsKindIsPending()
    {
        RecordingHandler handler = new();
        using CancellationTokenSource cts = new();
        TaskCompletionSource kindRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool tokenRequested = false;
        SharePointCredential credential = new(
            (_, _, _) =>
            {
                tokenRequested = true;
                return Task.FromResult<string?>(SpToken);
            },
            conversationTenantId: null,
            () =>
            {
                kindRequested.TrySetResult();
                return new TaskCompletionSource<string?>().Task;
            });

        Task<OpenedFileStream> open = OpenAsync(handler, credential, "file-tenant", cancellationToken: cts.Token);
        await kindRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(tokenRequested);
        Assert.Empty(handler.Calls);
    }

    /// <summary>A caller that already gave up isn't sent a token request, as well as no download request.</summary>
    [Fact]
    public async Task DoesNotRequestAToken_WhenTheCallerHasAlreadyCancelled()
    {
        RecordingHandler handler = new();
        List<(string Scope, string TenantId)> tokenRequests = [];
        using SpanCapture spans = new();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => OpenAsync(handler, Credential(calls: tokenRequests), "file-tenant", cancellationToken: new CancellationToken(canceled: true)));

        Assert.Empty(tokenRequests);
        Assert.Empty(spans.AuthOutbound());
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RaisesFileUrlExpired_WithoutRetrying_EvenThoughATokenWasSent(HttpStatusCode status)
    {
        RecordingHandler handler = new(status);

        FileUrlExpiredException error = await Assert.ThrowsAsync<FileUrlExpiredException>(() => OpenAsync(handler, Credential(), "file-tenant", UrlExpiringAt(-60)));

        Assert.Equal(FileUrlExpiredReason.FirstFetch, error.Reason);
        Assert.Equal(Sent, Assert.Single(handler.Calls).Authorization);
    }

    [Fact]
    public async Task ThreadsTheAttachmentTenantAndTheSharePointCredential_ThroughToTheRequest()
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message };
        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = AttachmentContentType.FileDownloadInfo,
                Name = "report.pdf",
                Content = new { downloadUrl = DownloadUrl.OriginalString, tenantId = "file-tenant" },
            }
        ]);

        Conversation conversation = new("conv-1");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement("personal");
        core.Conversation = conversation;

        RecordingHandler handler = new();
        List<(string Scope, string TenantId)> calls = [];
        FilesAccessor accessor = new(
            MessageActivity.FromActivity(core),
            NullLogger.Instance,
            new FileDownloader(new HttpClient(handler)),
            sharePointCredential: Credential(conversationTenantId: "conversation-tenant", calls: calls));

        IncomingFile? file = await accessor.FirstAsync();

        Assert.NotNull(file);
        Assert.Equal("bytes", (await file.DownloadAsync()).Text());
        Assert.Equal((Scope, "file-tenant"), Assert.Single(calls));
        Assert.Equal(Sent, Assert.Single(handler.Calls).Authorization);
    }
}
