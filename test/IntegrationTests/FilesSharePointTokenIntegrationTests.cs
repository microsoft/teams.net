// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Schema;
using Xunit.Abstractions;

namespace IntegrationTests;

/// <summary>
/// Live coverage for the SharePoint token a download URL is sent with: a bot's, when its app has a certificate or
/// federated identity credential, and an agentic app instance's own.
/// <para><b>The token is real.</b> <c>ctx.Files</c> picks the app's SharePoint credential, and the download helper
/// requests the token for <c>https://{host}/.default</c> in the conversation's tenant, the way it does on a running bot.
/// The test decodes the token's claims itself rather than with SDK code, so a bug in the SDK's own token handling can't
/// hide behind it.</para>
/// <para><b>The download request never leaves the process.</b> A handler in place of the network keeps what the
/// request carried and answers with stand-in bytes, so no SharePoint site or file is needed and the token goes nowhere.
/// Nothing here prints the token or the download URL.</para>
/// <para><b>Gated.</b> The bot's test skips unless <c>TEST_SHAREPOINT_ROOT</c>, <c>AzureAd__ClientId</c>, a certificate or federated
/// identity credential entry in <c>AzureAd__ClientCredentials</c>, and a tenant ID in <c>AzureAd__TenantId</c> are all
/// set. The runsettings files configure only a client secret, so it skips in the live suites. The agentic app instance's test
/// needs any entry in <c>AzureAd__ClientCredentials</c>, such as the client secret, and <c>TEST_AGENTIC_APPID</c>. See the README.</para>
/// </summary>
public class FilesSharePointTokenIntegrationTests
{
    /// <summary>SharePoint's application ID, which Entra usually puts in <c>aud</c> for a token requested for a SharePoint host.</summary>
    private const string SharePointAppId = "00000003-0000-0ff1-ce00-000000000000";

    private static readonly byte[] StandInBytes = "stand-in file bytes"u8.ToArray();

    private readonly ITestOutputHelper _output;

    public FilesSharePointTokenIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// On a bot turn whose app has a certificate or federated identity credential, a download URL that isn't
    /// pre-authorized is sent with the bot's SharePoint token.
    /// <para>The test checks that the token's <c>aud</c> is SharePoint and its <c>tid</c> is the tenant the file lives in.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task BotTurnWithACertificateOrFederatedIdentityCredential_SendsTheBotsSharePointToken()
    {
        (Uri root, IConfiguration configuration, Guid tenant) = CertificateAppSettings();

        // It has no query parameter that makes it pre-authorized, so the download helper sends it only with the bot's token.
        Uri downloadUrl = new(root, "/personal/integration-file.txt");
        SentRequest sent = new();

        await using ServiceProvider provider = BotServices(configuration, sent);
        Context<MessageActivity> context = new(provider.GetRequiredService<TeamsBotApplication>(), BotTurnWith(downloadUrl, tenant));

        // Not Assert.Single, whose failure message would print each file with its download URL.
        IList<IncomingFile> files = await context.Files.ListAsync();
        Assert.True(files.Count == 1, $"expected the turn's one file to be listed, got {files.Count}");

        DownloadedFile downloaded = await files[0].DownloadAsync();

        // None of these print the token, the URL or the bytes.
        Assert.True(downloaded.Bytes.AsSpan().SequenceEqual(StandInBytes), "the download didn't return the stand-in handler's bytes");
        Assert.True(sent.Count == 1, $"expected one request, got {sent.Count}");
        Assert.True(sent.Url == downloadUrl, "the request wasn't sent to the file's download URL");
        Assert.Equal("Bearer", sent.Scheme);
        Assert.False(string.IsNullOrEmpty(sent.Token), "the request carried no token");

        using JsonDocument? claims = ClaimsOf(sent.Token);
        Assert.NotNull(claims);

        // The audiences the downloader accepts for this host: SharePoint's app ID, alone or followed by `/`, or the host that was requested.
        string? audience = StringClaim(claims.RootElement, "aud");
        string requestedHost = root.GetLeftPart(UriPartial.Authority);
        Assert.True(
            string.Equals(audience, SharePointAppId, StringComparison.OrdinalIgnoreCase)
                || (audience?.StartsWith(SharePointAppId + "/", StringComparison.OrdinalIgnoreCase) ?? false)
                || string.Equals(audience?.TrimEnd('/'), requestedHost, StringComparison.OrdinalIgnoreCase),
            $"the token's audience isn't SharePoint: {audience}");
        Assert.True(
            Guid.TryParse(StringClaim(claims.RootElement, "tid"), out Guid issuedIn) && issuedIn == tenant,
            "the token wasn't issued in the tenant AzureAd__TenantId names");

        _output.WriteLine("a bot turn with a certificate or federated identity credential sent the download URL the bot's SharePoint token");
    }

    /// <summary>
    /// On an agentic app instance's turn, a download URL that isn't pre-authorized is sent with the agentic app instance's own
    /// SharePoint token, never the bot's.
    /// <para>The test checks that the token's <c>aud</c> is SharePoint, its <c>tid</c> is the tenant the file lives in,
    /// and its <c>appid</c> (or <c>azp</c>) is the agentic app instance's app ID. It needs only a client secret, so it runs in
    /// the live suites when <c>TEST_SHAREPOINT_ROOT</c> and <c>TEST_AGENTIC_APPID</c> are set.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticAppInstanceTurn_SendsTheAgenticAppInstancesOwnSharePointToken()
    {
        (Uri root, IConfiguration configuration, Guid tenant, string agenticAppId) = AgenticAppInstanceSettings();

        Uri downloadUrl = new(root, "/personal/integration-file.txt");
        SentRequest sent = new();

        await using ServiceProvider provider = BotServices(configuration, sent);
        Context<MessageActivity> context = new(
            provider.GetRequiredService<TeamsBotApplication>(),
            AgenticAppInstanceTurnWith(downloadUrl, tenant, agenticAppId, configuration["AzureAd:ClientId"]!));

        IList<IncomingFile> files = await context.Files.ListAsync();
        Assert.True(files.Count == 1, $"expected the turn's one file to be listed, got {files.Count}");

        DownloadedFile downloaded = await files[0].DownloadAsync();

        Assert.True(downloaded.Bytes.AsSpan().SequenceEqual(StandInBytes), "the download didn't return the stand-in handler's bytes");
        Assert.True(sent.Count == 1, $"expected one request, got {sent.Count}");
        Assert.True(sent.Url == downloadUrl, "the request wasn't sent to the file's download URL");
        Assert.Equal("Bearer", sent.Scheme);
        Assert.False(string.IsNullOrEmpty(sent.Token), "the request carried no token");

        using JsonDocument? claims = ClaimsOf(sent.Token);
        Assert.NotNull(claims);

        string? audience = StringClaim(claims.RootElement, "aud");
        string requestedHost = root.GetLeftPart(UriPartial.Authority);
        Assert.True(
            string.Equals(audience, SharePointAppId, StringComparison.OrdinalIgnoreCase)
                || (audience?.StartsWith(SharePointAppId + "/", StringComparison.OrdinalIgnoreCase) ?? false)
                || string.Equals(audience?.TrimEnd('/'), requestedHost, StringComparison.OrdinalIgnoreCase),
            $"the token's audience isn't SharePoint: {audience}");
        Assert.True(
            Guid.TryParse(StringClaim(claims.RootElement, "tid"), out Guid issuedIn) && issuedIn == tenant,
            "the token wasn't issued in the tenant AzureAd__TenantId names");

        // A boolean, so a failed assertion can't print the app ID the token was issued to.
        string? issuedTo = StringClaim(claims.RootElement, "appid") ?? StringClaim(claims.RootElement, "azp");
        Assert.True(
            string.Equals(issuedTo, agenticAppId, StringComparison.OrdinalIgnoreCase),
            "the token wasn't issued to the agentic app instance");

        _output.WriteLine("an agentic app instance's turn sent the download URL the agentic app instance's own SharePoint token");
    }

    /// <summary>
    /// On a turn that isn't from Teams, a download URL that isn't pre-authorized stops as an unexpected activity before
    /// anything is sent, whatever credential the app has.
    /// <para>Teams never sends such a turn. The app builds no SharePoint credential for it, so no token is requested.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task TurnNotFromTeams_StopsAsAnUnexpectedActivity_WithoutSendingAnything()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
            .AddEnvironmentVariables()
            .Build();
        Skip.If(string.IsNullOrWhiteSpace(configuration["AzureAd:ClientId"]), "the app has no client ID. Set AzureAd__ClientId.");

        Uri downloadUrl = new("https://contoso.sharepoint.com/personal/integration-file.txt");
        SentRequest sent = new();

        await using ServiceProvider provider = BotServices(configuration, sent);
        Context<MessageActivity> context = new(
            provider.GetRequiredService<TeamsBotApplication>(),
            BotTurnWith(downloadUrl, Guid.NewGuid(), channelId: "webchat"));

        IList<IncomingFile> files = await context.Files.ListAsync();
        Assert.True(files.Count == 1, $"expected the turn's one file to be listed, got {files.Count}");

        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => files[0].DownloadAsync());

        Assert.Equal(FileSharePointTokenReason.UnexpectedActivity, error.Reason);
        Assert.Equal("cannot download file: unexpected activity: not from Teams", error.Message);
        Assert.True(sent.Count == 0, $"expected no request, got {sent.Count}");
        _output.WriteLine("a turn that isn't from Teams stopped before the request");
    }

    /// <summary>
    /// The SharePoint root, the configuration, the tenant and the agentic app instance's app ID for an agentic app instance's test.
    /// Skips the test unless all of them are set. The skip messages name the settings, never their values.
    /// </summary>
    private static (Uri Root, IConfiguration Configuration, Guid Tenant, string AgenticAppId) AgenticAppInstanceSettings()
    {
        Skip.IfNot(
            Uri.TryCreate(Environment.GetEnvironmentVariable("TEST_SHAREPOINT_ROOT"), UriKind.Absolute, out Uri? root) && root.Scheme == Uri.UriSchemeHttps,
            "no SharePoint root is configured. Set TEST_SHAREPOINT_ROOT to an https SharePoint root in the bot's tenant, such as https://contoso.sharepoint.com.");

        string? agenticAppId = Environment.GetEnvironmentVariable("TEST_AGENTIC_APPID");
        Skip.If(string.IsNullOrWhiteSpace(agenticAppId), "no agentic app instance is configured. Set TEST_AGENTIC_APPID to an agentic app instance's app ID.");

        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
            .AddEnvironmentVariables()
            .Build();
        IConfigurationSection azureAd = configuration.GetSection("AzureAd");

        Skip.If(
            string.IsNullOrWhiteSpace(azureAd["ClientId"]) || !azureAd.GetSection("ClientCredentials").GetChildren().Any(),
            "the app has no credentials. Set AzureAd__ClientId and an entry in AzureAd__ClientCredentials.");
        Skip.IfNot(
            Guid.TryParse(azureAd["TenantId"], out Guid tenant),
            "AzureAd__TenantId isn't a tenant ID. Set it to the ID of the tenant that owns TEST_SHAREPOINT_ROOT.");

        return (root, configuration, tenant, agenticAppId!);
    }

    /// <summary>
    /// The SharePoint root, the configuration and the tenant for a test whose app has a certificate or federated
    /// identity credential. Skips the test unless all of them are set. The skip messages name the settings, never their values.
    /// </summary>
    private static (Uri Root, IConfiguration Configuration, Guid Tenant) CertificateAppSettings()
    {
        Skip.IfNot(
            Uri.TryCreate(Environment.GetEnvironmentVariable("TEST_SHAREPOINT_ROOT"), UriKind.Absolute, out Uri? root) && root.Scheme == Uri.UriSchemeHttps,
            "no SharePoint root is configured. Set TEST_SHAREPOINT_ROOT to an https SharePoint root in the bot's tenant, such as https://contoso.sharepoint.com.");

        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
            .AddEnvironmentVariables()
            .Build();
        IConfigurationSection azureAd = configuration.GetSection("AzureAd");

        // Each entry is bound the way the SDK binds it, so it counts here exactly when it counts for the app.
        Skip.If(
            string.IsNullOrWhiteSpace(azureAd["ClientId"])
                || !azureAd.GetSection("ClientCredentials").GetChildren().Any(entry => entry.Get<CredentialDescription>()?.CredentialType is CredentialType.Certificate or CredentialType.SignedAssertion),
            "the app has no certificate or federated identity credential. Set AzureAd__ClientId and a certificate or federated identity credential entry in AzureAd__ClientCredentials.");
        Skip.IfNot(
            Guid.TryParse(azureAd["TenantId"], out Guid tenant),
            "AzureAd__TenantId isn't a tenant ID. Set it to the ID of the tenant that owns TEST_SHAREPOINT_ROOT.");

        return (root, configuration, tenant);
    }

    /// <summary>The bot's services. With <paramref name="sent"/>, a stand-in handler answers downloads in place of the network and keeps what each request carried.</summary>
    private ServiceProvider BotServices(IConfiguration configuration, SentRequest? sent)
    {
        ServiceCollection services = new();
        services.AddLogging(builder =>
        {
            builder.AddXUnit(_output);
            builder.AddFilter("System.Net", LogLevel.Warning);
            builder.AddFilter("Microsoft.Identity", LogLevel.Error);
            builder.AddFilter("Microsoft.Teams", LogLevel.Information);
        });
        services.AddSingleton(configuration);
        services.AddTeamsBotApplication();

        if (sent is not null)
        {
            // Replaces the network under the downloader's own handlers, which the hosting extensions registered above.
            services.AddHttpClient<FileDownloader>().ConfigurePrimaryHttpMessageHandler(() => new AnsweringHandler(sent));
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// A personal chat message to the bot carrying a file the way a bot turn does: a <c>downloadUrl</c>, no agentic IDs
    /// on the recipient, and the tenant on the conversation, where the app reads it. From Teams unless <paramref name="channelId"/> says otherwise.
    /// </summary>
    private static MessageActivity BotTurnWith(Uri downloadUrl, Guid tenant, ChannelAccount? recipient = null, string channelId = "msteams")
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message, ChannelId = channelId };

        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = AttachmentContentType.FileDownloadInfo,
                Name = "integration-file.txt",
                Content = new { downloadUrl, uniqueId = "integration-file", fileType = "txt" },
            }
        ]);

        Conversation conversation = new("integration-conversation");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement("personal");
        conversation.Properties["tenantId"] = JsonSerializer.SerializeToElement(tenant.ToString());
        core.Conversation = conversation;

        core.Recipient = recipient ?? new ChannelAccount { Id = "integration-bot", Name = "Integration Bot" };

        return MessageActivity.FromActivity(core);
    }

    /// <summary>The same message, sent to an agentic app instance: the recipient has an agentic app ID and blueprint ID but no agentic user ID.</summary>
    private static MessageActivity AgenticAppInstanceTurnWith(Uri downloadUrl, Guid tenant, string agenticAppId, string blueprintId)
    {
        ChannelAccount recipient = new()
        {
            Id = "integration-agentic-app-instance",
            Name = "Integration Agentic App Instance",
            AgenticAppId = agenticAppId,
            AgenticAppBlueprintId = blueprintId,
        };
        recipient.Properties["role"] = "agenticAppInstance";

        return BotTurnWith(downloadUrl, tenant, recipient);
    }

    /// <summary>The claims in a JWT, decoded from the JWT spec rather than with SDK code, or <c>null</c> when they don't decode.</summary>
    private static JsonDocument? ClaimsOf(string? token)
    {
        string[] segments = token?.Split('.') ?? [];

        if (segments.Length < 2)
        {
            return null;
        }

        string padded = segments[1].Replace('-', '+').Replace('_', '/');

        try
        {
            return JsonDocument.Parse(Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=')));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static string? StringClaim(JsonElement claims, string name)
        => claims.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>What the download's request carried, kept for the assertions and never printed.</summary>
    private sealed class SentRequest
    {
        public int Count { get; set; }

        public Uri? Url { get; set; }

        public string? Scheme { get; set; }

        public string? Token { get; set; }
    }

    /// <summary>
    /// Stands in for the network under the downloader's own handlers. It keeps what each request carried and answers with
    /// <see cref="StandInBytes"/>, so nothing leaves the process.
    /// </summary>
    private sealed class AnsweringHandler(SentRequest sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Count++;
            sent.Url = request.RequestUri;
            sent.Scheme = request.Headers.Authorization?.Scheme;
            sent.Token = request.Headers.Authorization?.Parameter;

            ByteArrayContent content = new(StandInBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
