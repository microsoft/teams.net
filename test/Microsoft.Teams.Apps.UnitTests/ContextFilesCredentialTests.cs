// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Apps.Clients;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Hosting;
using Microsoft.Teams.Core.Schema;
using Moq;

namespace Microsoft.Teams.Apps.UnitTests;

/// <summary>
/// That <c>ctx.Files</c> is handed a credential for the right actor.
/// <para>Credential selection and the accessor are each covered on their own, and both stay green if nothing connects them, leaving <c>ctx.Files</c> with no credential and every Graph path unreachable.</para>
/// </summary>
public class ContextFilesCredentialTests
{
    private const string ContentUrl = "https://contoso.sharepoint.com/personal/a/Documents/report.pdf";
    private const string DownloadUrl = "https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=odsp-unique-id";

    /// <summary>
    /// Captures the scope every acquisition is asked for, so the derived Graph scope is observable.
    /// <para>Fakes the Identity abstraction UNDERNEATH the provider rather than the provider itself, so the real <see cref="BotTokenProvider"/> runs: its option building, its agentic identity validation, and its scheme stripping are all exercised here rather than replaced by a stub that cannot get them wrong.</para>
    /// </summary>
    private sealed class RecordingTokenProvider
    {
        public List<string> Scopes { get; } = [];

        public List<string?> Tenants { get; } = [];

        public List<string?> OptionsNames { get; } = [];

        /// <summary>The tenant each agentic user acquisition is asked for, by scope.</summary>
        public List<(string Scope, string? Tenant)> AgenticUserTenants { get; } = [];

        public BotTokenProvider Provider { get; }

        public RecordingTokenProvider(string? configuredTenant = null)
        {
            Mock<IAuthorizationHeaderProvider> header = new();

            header
                .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string scope, AuthorizationHeaderProviderOptions options, CancellationToken _) =>
                {
                    Scopes.Add(scope);
                    Tenants.Add(options.AcquireTokenOptions.Tenant);
                    OptionsNames.Add(options.AcquireTokenOptions.AuthenticationOptionsName);
                    return Task.FromResult("Bearer app-token");
                });

            header
                .Setup(h => h.CreateAuthorizationHeaderAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<string> scopes, AuthorizationHeaderProviderOptions options, System.Security.Claims.ClaimsPrincipal? __, CancellationToken ___) =>
                {
                    Scopes.Add(scopes.Single());
                    AgenticUserTenants.Add((scopes.Single(), options.AcquireTokenOptions.Tenant));
                    return Task.FromResult("Bearer agent-token");
                });

            Provider = configuredTenant is null
                ? new BotTokenProvider(header.Object)
                : new BotTokenProvider(header.Object) { ApplicationOptions = new TenantOptions(configuredTenant) };
        }
    }

    /// <summary>Named MSAL options that configure only a tenant, under the token provider's default options name, and nothing under any other name.</summary>
    private sealed class TenantOptions(string tenantId) : IOptionsMonitor<MicrosoftIdentityApplicationOptions>
    {
        public MicrosoftIdentityApplicationOptions CurrentValue => Get(null);

        public MicrosoftIdentityApplicationOptions Get(string? name) => name == "AzureAd" ? new() { TenantId = tenantId } : new();

        public IDisposable? OnChange(Action<MicrosoftIdentityApplicationOptions, string?> listener) => null;
    }

    private static TeamsBotApplication BuildApp(Uri? graphBaseUrl = null, RecordingTokenProvider? tokenProvider = null, FileDownloader? fileDownloader = null)
    {
        Mock<UserTokenClient> mockUserTokenClient = new(
            new HttpClient(),
            new Mock<IConfiguration>().Object,
            NullLogger<UserTokenClient>.Instance);
        Mock<ConversationClient> mockConversationClient = new(new HttpClient(), NullLogger<ConversationClient>.Instance);

        ApiClient apiClient = new(new HttpClient(), mockConversationClient.Object, mockUserTokenClient.Object);

        return new TeamsBotApplication(
            apiClient,
            new HttpContextAccessor(),
            NullLogger<TeamsBotApplication>.Instance,
            new TeamsBotApplicationOptions { AppId = "test-app-id", GraphBaseUrl = graphBaseUrl },
            stateLoader: null,
            fileDownloader: fileDownloader)
        {
            // Back-filled rather than passed, because that is the only wiring path the SDK has: a constructor parameter would never reach a subclass.
            TokenProvider = tokenProvider?.Provider
        };
    }

    /// <summary>An inbound message carrying one uploaded file, and optionally an agentic recipient. <paramref name="recipient"/> replaces the recipient when given.</summary>
    private static MessageActivity ActivityWith(bool agenticRecipient, ChannelAccount? recipient = null, bool withDownloadUrl = true, string? activityTenant = "activity-tenant")
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message, ChannelId = "msteams" };

        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = AttachmentContentType.FileDownloadInfo,
                ContentUrl = new Uri(ContentUrl),
                Name = "report.pdf",
                Content = withDownloadUrl
                    ? new { downloadUrl = DownloadUrl, uniqueId = "odsp-unique-id", fileType = "pdf" }
                    : (object)new { uniqueId = "odsp-unique-id", fileType = "pdf" },
            }
        ]);

        Conversation conversation = new("conv-1");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement("personal");
        if (activityTenant is not null)
        {
            conversation.Properties["tenantId"] = JsonSerializer.SerializeToElement(activityTenant);
        }
        core.Conversation = conversation;

        core.Recipient = recipient ?? (agenticRecipient
            ? new ChannelAccount
            {
                Id = "bot-1",
                Name = "Test Bot",
                AgenticAppId = "agent-app",
                AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f",
                AgenticAppBlueprintId = "blueprint-id",
                TenantId = "tenant-id",
            }
            : new ChannelAccount { Id = "bot-1", Name = "Test Bot" });

        return MessageActivity.FromActivity(core);
    }

    private static async Task<GraphCredential?> CredentialOnFirstFileAsync(bool agenticRecipient, Uri? graphBaseUrl = null)
    {
        Context<MessageActivity> context = new(BuildApp(graphBaseUrl), ActivityWith(agenticRecipient));
        IncomingFile file = Assert.Single(await context.Files.ListAsync());

        return file.Credential;
    }

    [Fact]
    public async Task GivesFilesAnAgenticCredential_WhenTheInboundActivityCarriesAnAgenticUser()
    {
        GraphCredential? credential = await CredentialOnFirstFileAsync(agenticRecipient: true);

        Assert.NotNull(credential);
        Assert.Equal(FileActor.AgenticUser, credential.Actor);
    }

    [Fact]
    public async Task GivesFilesNoGraphCredential_OnABotTurn()
    {
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), ActivityWith(agenticRecipient: false));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());

        Assert.Null(file.Credential);
        Assert.Empty(provider.Scopes);
    }

    [Theory]
    [InlineData(null, null)] // a blueprint alone
    public async Task ReadsLikeABot_WhenTheRecipientIsNotAnAgenticUser(string? agenticAppId, string? agenticUserId)
    {
        // Only an agentic user, with both an agentic app ID and an agentic user ID, reads through Graph. Any other agentic recipient gets no Graph credential, so its turn reads files the way a bot's does: from the downloadUrl.
        // Without an agentic app ID it isn't sent any SharePoint token either, so a download URL that isn't pre-authorized stops before any request.
        RecordingTokenProvider provider = new();
        RecordingHandler handler = new();
        using HttpClient httpClient = new(handler);
        ChannelAccount recipient = new()
        {
            Id = "bot-1",
            Name = "Test Bot",
            AgenticAppId = agenticAppId,
            AgenticUserId = agenticUserId,
            AgenticAppBlueprintId = "blueprint-id",
            TenantId = "tenant-id",
        };
        Context<MessageActivity> context = new(
            BuildApp(tokenProvider: provider, fileDownloader: new FileDownloader(httpClient)),
            ActivityWith(agenticRecipient: true, recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => file.DownloadAsync());

        Assert.Null(file.Credential);
        Assert.Null(file.SharePointCredential);
        Assert.Equal(FileSharePointTokenReason.UnexpectedActivity, error.Reason);
        Assert.Equal("cannot download file: unexpected activity: agentic recipient has no agentic app ID", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(provider.Scopes);
    }

    [Fact]
    public async Task SendsTheAgenticAppInstancesOwnSharePointToken_OnAnAgenticAppInstancesTurn()
    {
        RecordingTokenProvider provider = new();
        ChannelAccount recipient = new() { Id = "bot-1", AgenticAppId = "agent-app", AgenticAppBlueprintId = "blueprint-id" };
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), ActivityWith(agenticRecipient: true, recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        SharePointCredential credential = file.SharePointCredential!;

        Assert.Null(file.Credential);
        Assert.Equal("agentic_app", await credential.GetKindAsync());
        Assert.Equal("app-token", await credential.GetTokenAsync("https://contoso.sharepoint.com/.default", "file-tenant"));
        Assert.Equal("https://contoso.sharepoint.com/.default", Assert.Single(provider.Scopes));
        Assert.Equal("file-tenant", Assert.Single(provider.Tenants));

        // The app's own options, which the agentic app token exchange starts from, never its SharePoint options.
        Assert.Equal("AzureAd", Assert.Single(provider.OptionsNames));
    }

    [Fact]
    public async Task SendsNoSharePointToken_AndSaysWhy_OnAnAgenticAppInstancesTurnWithNoAgenticAppId()
    {
        // Only the role marks the agentic app instance, so there's no app ID to get its token with. It must not fall back to the bot's token,
        // and must not be reported as a bot with no credential.
        RecordingTokenProvider provider = new();
        RecordingHandler handler = new();
        using HttpClient httpClient = new(handler);
        ChannelAccount recipient = new() { Id = "bot-1" };
        recipient.Properties["role"] = "agenticAppInstance";
        Context<MessageActivity> context = new(
            BuildApp(tokenProvider: provider, fileDownloader: new FileDownloader(httpClient)),
            ActivityWith(agenticRecipient: true, recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => file.DownloadAsync());

        Assert.Null(file.SharePointCredential);
        Assert.Equal(FileSharePointTokenReason.UnexpectedActivity, error.Reason);
        Assert.Equal("cannot download file: unexpected activity: agentic recipient has no agentic app ID", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(provider.Scopes);
    }

    [Theory]
    [InlineData("agent-app", null)]
    [InlineData(null, null)]
    public async Task DoesNotListAFileWithOnlyAContentUrl_WhenTheRecipientIsNotAnAgenticUser(string? agenticAppId, string? agenticUserId)
    {
        ChannelAccount recipient = new()
        {
            Id = "bot-1",
            Name = "Test Bot",
            AgenticAppId = agenticAppId,
            AgenticUserId = agenticUserId,
            AgenticAppBlueprintId = "blueprint-id",
            TenantId = "tenant-id",
        };
        Context<MessageActivity> context = new(BuildApp(), ActivityWith(agenticRecipient: true, recipient, withDownloadUrl: false));

        Assert.Empty(await context.Files.ListAsync());
    }

    // ==================== Agentic user's turn, from the wire ====================

    private const string AgenticUserIdValue = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f";

    /// <summary>A 1:1 message to an agentic user, with synthetic values.</summary>
    private static MessageActivity AgenticUserTurnFromWire(string recipient)
        => MessageActivity.FromActivity(CoreActivity.FromJsonString($$"""
        {
          "type": "message",
          "id": "1700000000000",
          "serviceUrl": "https://smba.trafficmanager.net/amer/",
          "channelId": "msteams",
          "from": { "id": "29:synthetic-user", "name": "Synthetic User", "aadObjectId": "00000000-0000-4000-8000-000000000001" },
          "recipient": {{recipient}},
          "conversation": { "id": "a:synthetic-conversation", "conversationType": "personal", "tenantId": "activity-tenant" },
          "attachments": [
            {
              "contentType": "application/vnd.microsoft.teams.file.download.info",
              "contentUrl": "{{ContentUrl}}",
              "name": "report.pdf",
              "content": {
                "downloadUrl": "https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=odsp-unique-id",
                "uniqueId": "odsp-unique-id",
                "fileType": "pdf"
              }
            }
          ]
        }
        """));

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }

    [Theory]
    [InlineData($$"""{ "id": "28:agent", "name": "Agent", "role": "agenticUser", "agenticUserId": "{{AgenticUserIdValue}}", "agenticAppId": "agent-app", "agenticAppBlueprintId": "blueprint-id", "tenantId": "tenant-id" }""")]
    [InlineData($$"""{ "id": "28:agent", "name": "Agent", "role": "agenticUser", "agenticUserId": "{{AgenticUserIdValue}}", "agenticAppId": "agent-app" }""")]
    [InlineData($$"""{ "id": "28:agent", "agenticUserId": "{{AgenticUserIdValue}}", "agenticAppId": "agent-app" }""")]
    public async Task ReadsAsTheAgenticUser_OnAnAgenticUsersTurnFromTheWire(string recipient)
    {
        // Only the agentic app ID and agentic user ID are needed, with or without a blueprint ID, tenant ID or role.
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(
            BuildApp(tokenProvider: provider),
            AgenticUserTurnFromWire(recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());

        Assert.Equal(FileActor.AgenticUser, file.Credential!.Actor);
        Assert.Equal("agent-token", await file.Credential.GetTokenAsync());
    }

    [Theory]
    [InlineData($$"""{ "id": "28:agent", "role": "agenticUser", "agenticUserId": "{{AgenticUserIdValue}}", "tenantId": "tenant-id" }""", "agentic app ID")]
    [InlineData("""{ "id": "28:agent", "role": "agenticUser", "agenticAppId": "agent-app", "tenantId": "tenant-id" }""", "agentic user ID")]
    [InlineData("""{ "id": "28:agent", "role": "agenticUser" }""", "agentic app ID or agentic user ID")]
    [InlineData("""{ "id": "28:agent", "role": "agenticUser", "agenticAppBlueprintId": "blueprint-id" }""", "agentic app ID or agentic user ID")]
    [InlineData($$"""{ "id": "28:agent", "agenticUserId": "{{AgenticUserIdValue}}" }""", "agentic app ID")]
    public async Task FailsBeforeAnyRequest_OnAnAgenticUsersTurnThatLacksAnId(string recipient, string missing)
    {
        // Never read as the bot: no app token, and no request is sent.
        RecordingTokenProvider provider = new();
        RecordingHandler handler = new();
        using HttpClient httpClient = new(handler);
        Context<MessageActivity> context = new(
            BuildApp(tokenProvider: provider, fileDownloader: new FileDownloader(httpClient)),
            AgenticUserTurnFromWire(recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(() => file.DownloadAsync());

        Assert.Equal(FileActor.AgenticUser, file.Credential!.Actor);
        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Equal($"cannot fetch file bytes through Graph: unexpected activity: agentic user recipient has no {missing}", error.Message);
        Assert.Empty(provider.Scopes);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CarriesTheConfiguredGraphHostOntoTheCredential()
    {
        // The host and the token travel together, so a sovereign deployment cannot end up authenticating against one cloud and addressing another.
        GraphCredential? credential = await CredentialOnFirstFileAsync(agenticRecipient: true, new Uri("https://graph.microsoft.us"));

        Assert.Equal(new Uri("https://graph.microsoft.us"), credential!.BaseUrlRoot);
    }

    [Theory]
    [InlineData(null, "https://graph.microsoft.com/.default")]
    [InlineData("https://graph.microsoft.us", "https://graph.microsoft.us/.default")]
    public async Task DerivesTheGraphScopeFromTheConfiguredHost(string? graphBaseUrl, string expectedScope)
    {
        // Derived rather than configured separately, so the host the request is addressed to and the audience the token is minted for cannot disagree.
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(
            BuildApp(graphBaseUrl is null ? null : new Uri(graphBaseUrl), provider),
            ActivityWith(agenticRecipient: true));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        await file.Credential!.GetTokenAsync();

        Assert.Equal(expectedScope, Assert.Single(provider.Scopes));
    }

    [Fact]
    public async Task ReportsNoToken_WhenTheAppWasBuiltWithoutATokenProvider()
    {
        // Constructed outside the hosting extensions, so there is nothing to acquire with. This must degrade to "no
        // credential", which surfaces as a named failure before any request, rather than throwing at fetch time.
        GraphCredential? credential = await CredentialOnFirstFileAsync(agenticRecipient: true);

        Assert.Null(await credential!.GetTokenAsync());
    }

    [Fact]
    public async Task GivesFilesASharePointCredential_OnANonAgenticTurn_WiredToTheSharePointTokenAndTheConversationTenant()
    {
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), ActivityWith(agenticRecipient: false));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        SharePointCredential? credential = file.SharePointCredential;

        Assert.NotNull(credential);
        Assert.Equal("activity-tenant", credential.ConversationTenantId);
        Assert.Empty(provider.Scopes);
        Assert.Equal("app-token", await credential.GetTokenAsync("https://contoso.sharepoint.com/.default", "file-tenant"));
        Assert.Equal("https://contoso.sharepoint.com/.default", Assert.Single(provider.Scopes));
        Assert.Equal("file-tenant", Assert.Single(provider.Tenants));

        // The options with the client secrets left out, because SharePoint doesn't support tokens issued for a client secret for file downloads.
        Assert.Equal("AzureAd.SharePoint", Assert.Single(provider.OptionsNames));
    }

    [Fact]
    public async Task GivesFilesNoSharePointCredential_OnAnAgenticUsersTurn()
    {
        // An agentic user's turn isn't sent the bot's token: its files are read through Graph with the agentic user's token.
        Context<MessageActivity> context = new(BuildApp(), ActivityWith(agenticRecipient: true));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());

        Assert.Null(file.SharePointCredential);
    }

    [Theory]
    [InlineData($$"""{ "id": "28:agent", "role": "agenticUser", "agenticUserId": "{{AgenticUserIdValue}}", "tenantId": "tenant-id" }""")]
    [InlineData("""{ "id": "28:agent", "role": "agenticUser" }""")]
    public async Task NeverSendsTheBotsSharePointToken_OnAnAgenticUsersTurnThatLacksAnId(string recipient)
    {
        // The file carries a `downloadUrl` the bot's SharePoint token could open. It must fail as the agentic user instead.
        RecordingTokenProvider provider = new();
        RecordingHandler handler = new();
        using HttpClient httpClient = new(handler);
        Context<MessageActivity> context = new(
            BuildApp(tokenProvider: provider, fileDownloader: new FileDownloader(httpClient)),
            AgenticUserTurnFromWire(recipient));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());

        Assert.NotNull(file.DownloadUrl);
        Assert.Null(file.SharePointCredential);

        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(() => file.DownloadAsync());

        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Empty(provider.Scopes);
        Assert.Empty(provider.OptionsNames);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GivesFilesASharePointCredentialWithNoToken_AndKindNone_WhenTheAppWasBuiltWithoutATokenProvider()
    {
        Context<MessageActivity> context = new(BuildApp(), ActivityWith(agenticRecipient: false));

        SharePointCredential credential = Assert.Single(await context.Files.ListAsync()).SharePointCredential!;

        Assert.Null(await credential.GetTokenAsync("https://contoso.sharepoint.com/.default", "file-tenant"));
        Assert.Equal("none", await credential.GetKindAsync());
    }

    /// <summary>A token provider built outside the SDK's registration has no options to read the kind from, so the kind isn't known and nothing is requested.</summary>
    [Fact]
    public async Task TheSharePointCredentialKindIsUnknown_WhenTheTokenProviderWasBuiltOutsideTheRegistration()
    {
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), ActivityWith(agenticRecipient: false));

        SharePointCredential credential = Assert.Single(await context.Files.ListAsync()).SharePointCredential!;

        Assert.Null(await credential.GetKindAsync());
        Assert.Empty(provider.Scopes);
    }

    /// <summary>Records the event id of each warning.</summary>
    private sealed class WarningLogger : ILogger
    {
        public List<int> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(eventId.Id);
            }
        }
    }

    [Fact]
    public async Task GivesFilesTheDownloadsSharePointCredential_SoTheTokenProviderWarnsWhenItFails()
    {
        // The token provider warns once when a download goes without a SharePoint token, but not when developer code calls GetSharePointTokenAsync itself.
        Mock<IAuthorizationHeaderProvider> header = new();
        header
            .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not-a-real-failure"));
        WarningLogger logger = new();
        BotTokenProvider provider = new(header.Object) { Logger = logger };
        TeamsBotApplication app = BuildApp();
        app.TokenProvider = provider;
        Context<MessageActivity> context = new(app, ActivityWith(agenticRecipient: false));
        SharePointCredential credential = Assert.Single(await context.Files.ListAsync()).SharePointCredential!;

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenAsync("https://contoso.sharepoint.com/.default", "file-tenant"));
        Assert.Empty(logger.Warnings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => credential.GetTokenAsync("https://contoso.sharepoint.com/.default", "file-tenant"));
        Assert.Equal(63, Assert.Single(logger.Warnings));
    }

    [Fact]
    public async Task ReadsFilesAsTheAgenticUser_AndAsksForNoAppToken_OnAnAgenticUsersTurn()
    {
        // A Graph share link uses the agentic user's Graph token and an inline image the turn's Bot API token. With no SharePoint credential,
        // the bot's app-only tokens are never asked for.
        RecordingTokenProvider provider = new();
        TeamsBotApplication app = BuildApp(tokenProvider: provider);
        IncomingFile file = Assert.Single(await new Context<MessageActivity>(app, ActivityWith(agenticRecipient: true)).Files.ListAsync());
        IncomingFile image = Assert.Single(await new Context<MessageActivity>(app, InlineImageActivityWith(agenticRecipient: true)).Files.ListAsync());

        Assert.Null(file.SharePointCredential);
        Assert.Equal(FileActor.AgenticUser, file.Credential!.Actor);
        Assert.Equal(FileActor.AgenticUser, image.BotApiCredential!.Actor);
        Assert.NotNull(await file.Credential.GetTokenAsync());
        Assert.NotNull(await image.BotApiCredential.GetTokenAsync());

        Assert.Equal(new[] { "https://graph.microsoft.com/.default", "https://botapi.skype.com/.default" }, provider.Scopes);
        Assert.Empty(provider.OptionsNames);
    }

    /// <summary>
    /// The agentic user's file token is acquired in the recipient's own tenant, or the activity's when the recipient carries none, as in the TypeScript and Python SDKs.
    /// The inline image token keeps no tenant, matching the turn's API client.
    /// </summary>
    [Theory]
    [InlineData("recipient-tenant", "recipient-tenant")]
    [InlineData(null, "activity-tenant")]
    [InlineData("", "activity-tenant")]
    public async Task AcquiresTheAgenticUsersFileToken_InTheRecipientsTenant_ElseTheActivitys(string? recipientTenant, string expectedTenant)
    {
        RecordingTokenProvider provider = new();
        TeamsBotApplication app = BuildApp(tokenProvider: provider);
        ChannelAccount recipient = new()
        {
            Id = "bot-1",
            AgenticAppId = "agent-app",
            AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f",
            TenantId = recipientTenant,
        };
        IncomingFile file = Assert.Single(await new Context<MessageActivity>(app, ActivityWith(agenticRecipient: true, recipient)).Files.ListAsync());
        IncomingFile image = Assert.Single(await new Context<MessageActivity>(app, InlineImageActivityWith(agenticRecipient: true)).Files.ListAsync());

        await file.Credential!.GetTokenAsync();
        await image.BotApiCredential!.GetTokenAsync();

        Assert.Equal(
            new (string, string?)[] { ("https://graph.microsoft.com/.default", expectedTenant), ("https://botapi.skype.com/.default", null) },
            provider.AgenticUserTenants);
    }

    /// <summary>
    /// With no recipient or activity tenant, the file token is acquired in the configured tenant, as in the TypeScript and Python SDKs, and the read fails before any token request when none is configured.
    /// A token provider built outside the SDK's registration has no options to read, so the acquisition goes ahead without a tenant.
    /// </summary>
    [Theory]
    [InlineData("configured-tenant", true)]
    [InlineData("", false)]
    [InlineData(null, true)]
    public async Task AcquiresTheAgenticUsersFileToken_InTheConfiguredTenant_AndFailsWhenThereIsNone(string? configuredTenant, bool acquires)
    {
        RecordingTokenProvider provider = new(configuredTenant);
        ChannelAccount recipient = new() { Id = "bot-1", AgenticAppId = "agent-app", AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f" };
        IncomingFile file = Assert.Single(await new Context<MessageActivity>(BuildApp(tokenProvider: provider), ActivityWith(agenticRecipient: true, recipient, activityTenant: null)).Files.ListAsync());

        if (acquires)
        {
            Assert.NotNull(await file.Credential!.GetTokenAsync());
            // No override, so Microsoft.Identity.Web acquires in the configured tenant.
            Assert.Equal(new (string, string?)[] { ("https://graph.microsoft.com/.default", null) }, provider.AgenticUserTenants);
        }
        else
        {
            FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(() => file.DownloadAsync());
            Assert.Equal("tenantId is required to get an agentic user token", error.Cause);
            Assert.Equal("cannot fetch file bytes through Graph: the agentic user's token could not be acquired (tenantId is required to get an agentic user token)", error.Message);
            Assert.Empty(provider.Scopes);
        }
    }

    // ==================== Inline images ====================

    private const string ServiceUrl = "https://smba.trafficmanager.net/amer/";

    /// <summary>An inbound message carrying one pasted inline image, and optionally an agentic recipient.</summary>
    private static MessageActivity InlineImageActivityWith(bool agenticRecipient)
    {
        MessageActivity activity = ActivityWith(agenticRecipient);
        CoreActivity core = new()
        {
            Type = TeamsActivityTypes.Message,
            ServiceUrl = new Uri(ServiceUrl),
            Conversation = activity.Conversation,
            Recipient = activity.Recipient,
        };

        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = new AttachmentContentType("image/*"),
                ContentUrl = new Uri($"{ServiceUrl}v3/attachments/a1/views/original"),
            }
        ]);

        return MessageActivity.FromActivity(core);
    }

    [Theory]
    [InlineData(true, "https://botapi.skype.com/.default")]
    [InlineData(false, "https://api.botframework.com/.default")]
    public async Task ReadsInlineImagesWithTheTurnsBotApiToken_AndCarriesTheActivityServiceUrl(bool agenticRecipient, string expectedScope)
    {
        // Drives the real token provider, the shape production installs, rather than a stand-in token function.
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), InlineImageActivityWith(agenticRecipient));

        IncomingFile image = Assert.Single(await context.Files.ListAsync());
        BotApiCredential credential = image.BotApiCredential!;

        Assert.Equal(agenticRecipient ? FileActor.AgenticUser : FileActor.App, credential.Actor);
        Assert.Equal(new Uri(ServiceUrl), credential.ServiceUrl);
        Assert.Empty(provider.Scopes);

        Assert.NotNull(await credential.GetTokenAsync());
        Assert.Equal(expectedScope, Assert.Single(provider.Scopes));
    }

    [Fact]
    public async Task AcquiresTheBotApiAppTokenWithoutATenantOverride_MatchingTheTurnsApiClient()
    {
        RecordingTokenProvider provider = new();
        Context<MessageActivity> context = new(BuildApp(tokenProvider: provider), InlineImageActivityWith(agenticRecipient: false));

        IncomingFile image = Assert.Single(await context.Files.ListAsync());
        await image.BotApiCredential!.GetTokenAsync();

        Assert.Null(Assert.Single(provider.Tenants));
    }

    [Fact]
    public async Task ReportsNoInlineImageToken_WhenTheAppWasBuiltWithoutATokenProvider()
    {
        Context<MessageActivity> context = new(BuildApp(), InlineImageActivityWith(agenticRecipient: false));

        IncomingFile image = Assert.Single(await context.Files.ListAsync());

        Assert.Null(await image.BotApiCredential!.GetTokenAsync());
    }

    /// <summary>Records which acquisition each call makes, and hands back a token that names it.</summary>
    private sealed class RecordingHeaderProvider
    {
        public List<string> Calls { get; } = [];

        public IAuthorizationHeaderProvider Object { get; }

        public RecordingHeaderProvider()
        {
            Mock<IAuthorizationHeaderProvider> header = new();

            header
                .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string scope, AuthorizationHeaderProviderOptions _, CancellationToken __) =>
                {
                    Calls.Add($"app {scope}");
                    return Task.FromResult("Bearer app-token");
                });

            header
                .Setup(h => h.CreateAuthorizationHeaderAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<string> scopes, AuthorizationHeaderProviderOptions _, System.Security.Claims.ClaimsPrincipal? __, CancellationToken ___) =>
                {
                    Calls.Add($"agentic {scopes.Single()}");
                    return Task.FromResult("Bearer agentic-token");
                });

            Object = header.Object;
        }
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    private static AgenticIdentity? BotApiIdentity(string shape) => shape switch
    {
        "none" => null,
        "blueprint" => new AgenticIdentity { AgenticAppId = "agent-app", AgenticAppBlueprintId = "blueprint-id" },
        "no app" => new AgenticIdentity { AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f" },
        "non-GUID user" => new AgenticIdentity { AgenticAppId = "agent-app", AgenticUserId = "agentic-user" },
        "agentic user" => new AgenticIdentity { AgenticAppId = "agent-app", AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f" },
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    [Theory]
    [InlineData("none")]
    [InlineData("blueprint")]
    [InlineData("no app")]
    [InlineData("agentic user")]
    public async Task InlineImageToken_MatchesWhatTheTurnsApiClientSends(string shape)
    {
        // The inline image token is acquired beside the Bot API handler rather than through it, so this pins the two to the same identity and scope.
        AgenticIdentity? identity = BotApiIdentity(shape);

        RecordingHeaderProvider handlerHeaders = new();
        using BotAuthenticationHandler handler = new(handlerHeaders.Object, NullLogger<BotAuthenticationHandler>.Instance) { InnerHandler = new OkHandler() };
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri($"{ServiceUrl}v3/conversations"));
        request.Options.Set(BotAuthenticationHandler.AgenticIdentityKey, identity);
        using HttpResponseMessage response = await invoker.SendAsync(request, CancellationToken.None);

        RecordingHeaderProvider helperHeaders = new();
        TeamsBotApplication app = BuildApp();
        app.TokenProvider = new BotTokenProvider(helperHeaders.Object);
        BotApiCredential credential = FilesCredential.SelectInlineImage(identity, new Uri(ServiceUrl), app.GetBotApiTokenAsync);
        string? token = await credential.GetTokenAsync();

        Assert.Equal(handlerHeaders.Calls, helperHeaders.Calls);
        Assert.Equal(request.Headers.Authorization?.Parameter, token);
        Assert.Equal(Assert.Single(handlerHeaders.Calls).StartsWith("agentic ", StringComparison.Ordinal) ? FileActor.AgenticUser : FileActor.App, credential.Actor);
    }

    [Fact]
    public async Task InlineImageToken_IsNotAnAppToken_WhenTheAgenticUserIdIsNotAGuid()
    {
        // The turn's API client throws for this identity rather than sending an app token, so the inline image must not read as the app either.
        AgenticIdentity identity = BotApiIdentity("non-GUID user")!;

        RecordingHeaderProvider handlerHeaders = new();
        using BotAuthenticationHandler handler = new(handlerHeaders.Object, NullLogger<BotAuthenticationHandler>.Instance) { InnerHandler = new OkHandler() };
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri($"{ServiceUrl}v3/conversations"));
        request.Options.Set(BotAuthenticationHandler.AgenticIdentityKey, identity);
        await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(request, CancellationToken.None));

        RecordingHeaderProvider helperHeaders = new();
        TeamsBotApplication app = BuildApp();
        app.TokenProvider = new BotTokenProvider(helperHeaders.Object);
        BotApiCredential credential = FilesCredential.SelectInlineImage(identity, new Uri(ServiceUrl), app.GetBotApiTokenAsync);

        Assert.Null(await credential.GetTokenAsync());
        Assert.Equal(FileActor.AgenticUser, credential.Actor);
        Assert.Empty(handlerHeaders.Calls);
        Assert.Empty(helperHeaders.Calls);
    }
}
