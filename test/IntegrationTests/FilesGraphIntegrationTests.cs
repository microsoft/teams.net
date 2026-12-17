// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Handlers;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Hosting;
using Microsoft.Teams.Core.Schema;
using Xunit.Abstractions;

namespace IntegrationTests;

/// <summary>
/// Live Microsoft Graph coverage for the <c>graphShare</c> retrieval path:
/// <c>GET {graphHost}/v1.0/shares/{u!token}/driveItem/content</c>.
/// <para><b>Why these are not unit tests.</b> Every assertion here is about what <em>Graph</em> does, and the unit
/// suite mocks the transport entirely, so it can only assert that our encoder matches our own expectation. Four
/// things live only on the wire: that Graph accepts a <c>u!</c> token minted from a <c>Uri</c>-normalized C# string;
/// that our client follows Graph's documented 302 to storage and ends up with bytes; which application permission
/// actually suffices, where Graph's own two reference pages disagree; and what a well-formed token for a missing
/// item returns, which decides whether one of the error branches is reachable at all.</para>
/// <para><b>Everything here runs as an Agentic User</b>, because the SDK does not perform file handling via app
/// identity or user-delegated permissions on the developer's behalf.</para>
/// <para><b>Except the bot turns.</b> The expired download URL and the file with only a <c>contentUrl</c> check that a bot
/// turn never reaches Graph. The last region runs a bot turn on an app with no SharePoint credential, so it needs no
/// agentic user, and checks which download URLs the download helper still fetches without a token.</para>
/// <para><b>What they still do not prove.</b> Nothing here is end-to-end file receive. These URLs come from a file
/// the fixture seeded or a file an operator provisioned, not from a Teams attachment, because no automated route
/// mints one. Manual e2e through <c>samples/AIFileAnalysisBot</c> remains the only evidence for that.</para>
/// <para><b>Cost.</b> Zero Teams API calls, so nothing here touches the quota the runbook warns about. One token
/// acquisition and at most three Graph calls in fixture setup, one Graph call per test.</para>
/// </summary>
public class FilesGraphIntegrationTests : IClassFixture<GraphFilesFixture>
{
    private readonly GraphFilesFixture _f;
    private readonly ITestOutputHelper _output;

    public FilesGraphIntegrationTests(GraphFilesFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _f.OutputHelper = output;
        _output = output;
    }

    private FileDownloader Downloader => _f.ServiceProvider.GetRequiredService<FileDownloader>();

    /// <summary>
    /// Skip, with the fixture's own account of what was missing, when a live Graph read could not be set up.
    /// Also records the permissions every result below was obtained under, so "it worked" is never ambiguous about
    /// which grant made it work.
    /// </summary>
    private void RequireResolvableItem()
    {
        Skip.If(_f.UnavailableReason is not null, _f.UnavailableReason ?? string.Empty);
        Skip.If(_f.ItemContentUrl is null, "no item was resolved");

        _output.WriteLine($"token permissions: {string.Join(", ", _f.TokenPermissions)}");
        _output.WriteLine($"item: {_f.ItemProvenance}");
    }

    private GraphCredential Credential(Action? onAcquire = null) => new(
        FileActor.AgenticUser,
        _ =>
        {
            onAcquire?.Invoke();
            return Task.FromResult(_f.AgentToken);
        },
        _f.GraphRoot);

    /// <summary>The app as the hosting extensions build it, so <c>ctx.Files</c> selects the identity and gets its token the way a running bot does.</summary>
    private TeamsBotApplication App => _f.ServiceProvider.GetRequiredService<TeamsBotApplication>();

    /// <summary>
    /// A personal chat message to the configured agentic app instance, carrying the fixture's file as a <c>contentUrl</c>.
    /// </summary>
    /// <param name="agenticUserId">The agentic user the message is for, or <c>null</c> for the agentic app instance acting as itself.</param>
    /// <param name="role">The recipient's <c>role</c>, or <c>null</c> to send none.</param>
    /// <param name="agenticAppInstance">Whether the recipient is the agentic app instance, or a bot with no agentic IDs.</param>
    private MessageActivity TurnFor(string? agenticUserId, string? role = null, bool agenticAppInstance = true)
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message };

        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = AttachmentContentType.FileDownloadInfo,
                ContentUrl = _f.ItemContentUrl,
                Name = "integration-file.txt",
                Content = new { uniqueId = "integration-file", fileType = "txt" },
            }
        ]);

        Conversation conversation = new("integration-conversation");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement("personal");
        core.Conversation = conversation;

        core.Recipient = new ChannelAccount
        {
            Id = "integration-bot",
            Name = "Integration Bot",
            AgenticAppId = agenticAppInstance ? _f.Identity!.AgenticAppId : null,
            AgenticUserId = agenticUserId,
            TenantId = _f.Identity!.TenantId,
        };

        if (role is not null)
        {
            core.Recipient.Properties["role"] = role;
        }

        return MessageActivity.FromActivity(core);
    }

    private static async Task<byte[]> DrainAsync(OpenedFileStream stream)
    {
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);

        return buffer.ToArray();
    }

    /// <summary>
    /// The headline assertion: real bytes come back through the shipped downloader, for an item addressed only by
    /// its browsable URL.
    /// <para>Everything between the <c>contentUrl</c> and the bytes is real: our <c>u!</c> encoding of a
    /// <c>Uri</c>-normalized string, our <c>/v1.0/shares/{token}/driveItem/content</c> URL shape, a live Graph
    /// authorization decision, Graph's 302 to SharePoint, and our HTTP client following it. A mocked transport can
    /// reproduce the shape of this and none of the substance.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task GraphShare_FetchesRealBytes_ThroughTheShippedDownloader()
    {
        RequireResolvableItem();

        await using OpenedFileStream stream = await Downloader.OpenFileStreamAsync(
            ConversationType.Personal,
            downloadUrl: null,
            contentUrl: _f.ItemContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential: Credential(),
            CancellationToken.None);

        byte[] bytes = await DrainAsync(stream);

        Assert.NotEmpty(bytes);

        // The URL the downloader actually built, not one the test rebuilt. Asserting on it means a change to the
        // endpoint shape cannot pass by coincidence of some other URL also returning bytes.
        Assert.Contains("/v1.0/shares/u!", stream.SourceUrl.OriginalString, StringComparison.Ordinal);
        Assert.EndsWith("/driveItem/content", stream.SourceUrl.OriginalString, StringComparison.Ordinal);

        if (_f.SeededBytes.Length > 0)
        {
            // Only checkable when the fixture wrote the file. Proves the redirect landed on the right item rather
            // than on some other readable one, which a mere 200 would not.
            Assert.Equal(_f.SeededBytes, bytes);
        }

        _output.WriteLine($"fetched {bytes.Length} bytes, contentType={stream.ContentType}");
    }

    /// <summary>
    /// A well-formed sharing token for an item that does not exist collapses onto <c>AccessDenied</c>, not
    /// <c>NotFound</c>.
    /// <para><b>Measured against live Graph.</b> Four different
    /// "item is not there" shapes were tried against the BAMI test tenant: a missing file in a real folder, a
    /// missing folder on a real site, a nonexistent personal site, and an entirely foreign host. <b>All four returned
    /// 403 <c>accessDenied</c>, "The sharing link no longer exists, or you do not have permission to access it."</b>
    /// None returned 404. Only a malformed token behaves differently, at <c>400 invalidRequest</c>.</para>
    /// <para>So a 404 has no producer on this path. That is Graph behaving correctly rather than a Graph bug:
    /// telling an unauthorized caller whether a resource exists is an information disclosure, so the two answers are
    /// deliberately merged. This is also why <see cref="FileAccessException.Status"/> is carried verbatim: the
    /// status is the only thing that separates a rejected token from an insufficient grant, and it cannot separate a
    /// missing item from an unshared one.</para>
    /// <para>If Graph ever splits them, this goes red, which is a change worth being told about.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task GraphShare_CollapsesAMissingItemOntoAccessDenied()
    {
        RequireResolvableItem();

        // Built by string append on OriginalString rather than through UriBuilder. UriBuilder writes the default port
        // back out explicitly (`https://host:443/...`), which changes the bytes the `u!` token encodes and therefore
        // the item it addresses, so the result would be attributable to the port rather than to the missing file.
        // That is the same Uri-normalization hazard this whole path carries in C#, met here in the test itself.
        string original = _f.ItemContentUrl!.OriginalString;
        int query = original.IndexOf('?', StringComparison.Ordinal);
        string suffix = $"-{Guid.NewGuid():N}-does-not-exist.txt";
        Uri missing = new(query < 0
            ? original + suffix
            : string.Concat(original.AsSpan(0, query), suffix, original.AsSpan(query)));

        FileAccessException ex = await Assert.ThrowsAsync<FileAccessException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal,
                downloadUrl: null,
                contentUrl: missing,
                contentType: null,
                priorFetchSucceeded: false,
                credential: Credential(),
                CancellationToken.None));

        _output.WriteLine($"missing item resolved to status={ex.Status}, details={ex.Details}");

        Assert.Equal(403, ex.Status);
        Assert.Equal(FileActor.AgenticUser, ex.Actor);

        // ReadServiceErrorAsync returns null on an empty body, and an accessDenied carrying no message tells a
        // developer nothing about which of the two causes they are looking at.
        Assert.False(string.IsNullOrEmpty(ex.Details), "Graph returned no diagnosable error body for a missing item");
    }

    /// <summary>
    /// The Agentic User's Graph token carries a file-capable scope, as an assertion rather than a precondition.
    /// <para>An Agentic User owns a drive, so the fixture seeds into <c>/me/drive</c> and the tests above read
    /// the bytes back as the agent with no sharing step at all. Sharing is still the only way to reach a
    /// file the agent did not create, which is the real inbound shape, so manual e2e still carries that leg.</para>
    /// <para>What this adds over the fixture is the difference between a skip and a red. The fixture <em>skips</em>
    /// when the token carries no file scope, because an unconsented tenant should not produce a wall of red. But a
    /// blueprint whose Graph grant has lapsed then reports
    /// "skipped" and looks like nothing is wrong. This asserts the same condition so that case fails loudly.</para>
    /// </summary>
    // No Timeout: this reads state the fixture already acquired and makes no call of its own, and xUnit rejects
    // Timeout on a synchronous test.
    [SkippableFact]
    [Trait("Category", "Files")]
    public void AgenticUser_GraphToken_CarriesAFileCapableScope()
    {
        // A token that never arrived is an environment problem: no identity configured, an expired tenant, a network
        // failure. None of those are the condition under test, and failing on them would be a false red that teaches
        // people to ignore this. Only a token that DID arrive can be judged on what it carries.
        Skip.If(
            string.IsNullOrEmpty(_f.AgentToken),
            _f.UnavailableReason ?? "no Agentic User Graph token was acquired");

        // `.default` is what the SDK asks for, so what comes back is whatever the blueprint holds. Asserting that a
        // file-capable scope is among them is the only check that fails when a grant lapses; asking for the scope by
        // name instead returns AADSTS1002012 even when a strictly broader grant exists, which reads like a missing
        // permission and is not one.
        _output.WriteLine($"agentic token scopes: {string.Join(", ", _f.TokenPermissions)}");

        // Deliberately an assertion and not another Skip. The fixture skips this condition so an unconsented tenant
        // reports skips rather than red; that is right for the tests that need an item, and wrong here, because a
        // lapsed blueprint grant reporting "skipped" is exactly the failure this exists to catch.
        Assert.Contains(_f.TokenPermissions, s =>
            s.StartsWith("Files.", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Sites.", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An expired download URL's 401 is terminal and doesn't reach for Graph, checked against a real 401 rather than a mock.
    /// <para><b>The 401 is real; the expiry is synthetic.</b> An unauthenticated Graph endpoint stands in for an expired download URL, because a real one can't be produced on demand. The URL's grant expired an hour ago, so the 401 is reported as <c>FileUrlExpiredException</c> and no Graph token is requested.</para>
    /// <para>The contentUrl is supplied deliberately. It is the locator a Graph fallback would use, so passing
    /// it proves the URL is terminal <em>because there is no recovery</em>, rather than because the test withheld
    /// the means to recover.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task ExpiredPreauthUrl_IsTerminal_AndDoesNotReachForGraph()
    {
        RequireResolvableItem();

        int acquisitions = 0;

        // A genuine live 401 from a first-party service, standing in for an expired download URL. The existing
        // FilesIntegrationTests already leans on this endpoint for the same reason. The grant in it expired an hour ago,
        // so the 401 is read as an expired URL.
        Uri expired = new($"{_f.GraphRoot.ToString().TrimEnd('/')}/v1.0/me?tempauth={FilesIntegrationTests.GrantExpiringAt(-60 * 60)}");

        await Assert.ThrowsAsync<FileUrlExpiredException>(
            () => Downloader.OpenFileStreamAsync(
                ConversationType.Personal,
                downloadUrl: expired,
                contentUrl: _f.ItemContentUrl,
                contentType: null,
                priorFetchSucceeded: true,
                credential: Credential(() => acquisitions++),
                CancellationToken.None));

        // No recovery was attempted, so no Graph token was ever needed. This is the assertion that would have caught
        // the removal silently regressing back into a fetch.
        Assert.Equal(0, acquisitions);

        _output.WriteLine("an expired pre-authorized URL failed terminally without reaching for a Graph token");
    }

    /// <summary>
    /// An agentic user's turn reads a file through Graph in every scope, without asking for the bot's SharePoint token.
    /// <para>The card carries the tenant from <c>AzureAd__TenantId</c>, as a bot's file card does, so its <c>downloadUrl</c> is left unread and the file is read through its <c>contentUrl</c>.
    /// The test relies on <c>AzureAd__TenantId</c> being set.
    /// The <c>downloadUrl</c> is a live first-party 401 with the query parameter of a pre-authorized URL, so a direct request to it would fail the test with <see cref="FileAccessException"/>.</para>
    /// </summary>
    [SkippableTheory(Timeout = 30000)]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    [Trait("Category", "Files")]
    public async Task AgenticUserTurn_ReadsThroughGraph_InEveryScope(string scope)
    {
        RequireResolvableItem();

        int acquisitions = 0;
        List<(string Scope, string TenantId)> sharePointRequests = [];

        // An agentic user's turn must never use this. It returns a token, so a bot turn would send the download URL with it.
        SharePointCredential sharePointCredential = new((tokenScope, tenantId, _) =>
        {
            sharePointRequests.Add((tokenScope, tenantId));
            return Task.FromResult<string?>(FilesIntegrationTests.SharePointTokenStandIn());
        });

        // The same endpoint the FilesIntegrationTests use for a live 401.
        Uri downloadUrl = new($"{_f.GraphRoot.ToString().TrimEnd('/')}/v1.0/me?tempauth=not-a-real-tempauth");

        await using OpenedFileStream stream = await Downloader.OpenIncomingFileStreamAsync(
            new ConversationType(scope),
            downloadUrl,
            contentUrl: _f.ItemContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential: Credential(() => acquisitions++),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: sharePointCredential,
            tenantId: Environment.GetEnvironmentVariable("AzureAd__TenantId"),
            teamsTurn: true,
            CancellationToken.None);

        byte[] bytes = await DrainAsync(stream);

        Assert.NotEmpty(bytes);
        Assert.Contains("/v1.0/shares/u!", stream.SourceUrl.OriginalString, StringComparison.Ordinal);
        Assert.Equal(1, acquisitions);
        Assert.Empty(sharePointRequests);

        _output.WriteLine($"an agentic user's turn in {scope} read {bytes.Length} bytes through Graph");
    }

    /// <summary>
    /// An agentic user's turn whose card carries a sharing link, with no tenant and no <c>tempauth</c>, reads the bytes through the link.
    /// <para>The link is an organization-scoped view link to the seeded item. The returned address has the encoded link replaced by <c>u!redacted</c>, which only a link read produces.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticUserTurn_ReadsTheFileThroughItsSharingLink()
    {
        RequireResolvableItem();
        (Uri? link, string? reason) = await _f.SharingLinkAsync();
        Skip.If(link is null, reason ?? "no sharing link");

        int acquisitions = 0;
        await using OpenedFileStream stream = await Downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            link,
            contentUrl: _f.ItemContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential: Credential(() => acquisitions++),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            CancellationToken.None);

        byte[] bytes = await DrainAsync(stream);

        Assert.Equal(_f.SeededBytes, bytes);
        Assert.True(stream.SourceUrl.OriginalString.EndsWith("/v1.0/shares/u!redacted/driveItem/content", StringComparison.Ordinal), "sourceUrl isn't the redacted link address");
        Assert.Equal(1, acquisitions);

        _output.WriteLine($"an agentic user's turn read {bytes.Length} bytes through the file's sharing link");
    }

    /// <summary>
    /// A sharing link Graph refuses falls back to the file's <c>contentUrl</c> and returns the bytes.
    /// <para>The seeded item's link with its share id altered, so Graph can't resolve it. Two token requests and the <c>contentUrl</c>'s own address, not <c>u!redacted</c>, show that a link read was tried and the <c>contentUrl</c> read produced the bytes.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticUserTurn_FallsBackToTheContentUrl_WhenGraphRefusesTheSharingLink()
    {
        RequireResolvableItem();
        (Uri? link, string? reason) = await _f.SharingLinkAsync();
        Skip.If(link is null, reason ?? "no sharing link");

        // The last path segment is the share id; a random one of the same length names no share.
        UriBuilder refused = new(link!);
        string path = refused.Path.TrimEnd('/');
        int segment = path.LastIndexOf('/') + 1;
        string randomId = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(path.Length - segment)).Replace('+', '-').Replace('/', '_')[..(path.Length - segment)];
        refused.Path = path[..segment] + randomId;

        int acquisitions = 0;
        await using OpenedFileStream stream = await Downloader.OpenIncomingFileStreamAsync(
            ConversationType.Personal,
            refused.Uri,
            contentUrl: _f.ItemContentUrl,
            contentType: null,
            priorFetchSucceeded: false,
            credential: Credential(() => acquisitions++),
            attachmentStyle: null,
            botApiCredential: null,
            sharePointCredential: null,
            tenantId: null,
            teamsTurn: true,
            CancellationToken.None);

        byte[] bytes = await DrainAsync(stream);

        Assert.Equal(_f.SeededBytes, bytes);
        Assert.Equal(2, acquisitions);
        Assert.DoesNotContain("u!redacted", stream.SourceUrl.OriginalString, StringComparison.Ordinal);
        Assert.Contains($"/v1.0/shares/{GraphFilesFixture.EncodeSharingUrl(_f.ItemContentUrl!.OriginalString)}/driveItem/content", stream.SourceUrl.OriginalString, StringComparison.Ordinal);

        _output.WriteLine($"an agentic user's turn fell back to the contentUrl and read {bytes.Length} bytes");
    }

    /// <summary>
    /// An agentic user's turn reads its file through <c>ctx.Files</c>, as the identity the app selects and with the app's own token for it.
    /// <para>The tests above hand the downloader a credential, so they would still pass if the app picked the wrong identity. This one builds the turn the way the app does.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticUserTurn_ReadsTheFileThroughCtxFiles()
    {
        RequireResolvableItem();

        // The app reads its Graph host from BotFramework:GraphBaseUrl and the fixture from TEST_GRAPH_BASEURL. If they differ, the token and the request would be for different clouds.
        Uri appGraphRoot = new(Environment.GetEnvironmentVariable("BotFramework__GraphBaseUrl") ?? "https://graph.microsoft.com");
        Skip.If(appGraphRoot != _f.GraphRoot, $"the app's Graph host ({appGraphRoot}) isn't the fixture's ({_f.GraphRoot}). Set BotFramework__GraphBaseUrl to match TEST_GRAPH_BASEURL.");

        Context<MessageActivity> context = new(App, TurnFor(_f.Identity!.AgenticUserId));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        DownloadedFile downloaded = await file.DownloadAsync();

        Assert.NotEmpty(downloaded.Bytes);

        if (_f.SeededBytes.Length > 0)
        {
            Assert.Equal(_f.SeededBytes, downloaded.Bytes);
        }

        _output.WriteLine($"an agentic user's turn read {downloaded.Bytes.Length} bytes through ctx.Files");
    }

    /// <summary>
    /// The same agentic app instance with no user reads like a bot, so it never lists the file the agentic user reads above.
    /// <para>The file carries only a <c>contentUrl</c>. Only an agentic user's turn reads through Graph, and a bot reads a file from its <c>downloadUrl</c>, so there is nothing to list.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticAppInstanceWithNoUser_ReadsLikeABot_AndDoesNotListAFileWithOnlyAContentUrl()
    {
        RequireResolvableItem();

        Context<MessageActivity> context = new(App, TurnFor(agenticUserId: null));

        Assert.Empty(await context.Files.ListAsync());
    }

    /// <summary>
    /// An agentic user's turn whose recipient has no agentic user ID fails closed: the download throws before any token is requested or request sent, and the file is never read as the bot.
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task AgenticUserTurn_WithNoAgenticUserId_FailsClosed()
    {
        RequireResolvableItem();

        Context<MessageActivity> context = new(App, TurnFor(agenticUserId: null, role: "agenticUser"));

        IncomingFile file = Assert.Single(await context.Files.ListAsync());
        FileCredentialException error = await Assert.ThrowsAsync<FileCredentialException>(() => file.DownloadAsync());

        Assert.Equal(FileActor.AgenticUser, error.Actor);
        Assert.Contains("no agentic user ID", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A bot's turn never reads a file through Graph, so <c>ctx.Files</c> doesn't list a file with only a <c>contentUrl</c>.
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task BotTurn_FileWithOnlyAContentUrl_IsNotListed()
    {
        // Needs no agentic user or file, so a made-up content URL on a bot turn stands in for one.
        Context<MessageActivity> context = new(App, BotTurnWith(contentUrl: new Uri("https://contoso.invalid/personal/report.docx")));

        Assert.Empty(await context.Files.ListAsync());
    }

    #region A bot turn with no SharePoint credential

    /// <summary>
    /// Skip when the app's config gives it a SharePoint credential, because these tests are about a bot without one.
    /// <para>A certificate or federated identity credential entry in <c>AzureAd:ClientCredentials</c> is one, and so is
    /// <c>AzureAd:ClientId</c> with no entries at all, which the SDK reads as managed identity. A client secret isn't,
    /// because SharePoint doesn't support tokens issued for a client secret for file downloads. The live harness
    /// configures only a client secret, so these run there.</para>
    /// </summary>
    private void SkipIfTheAppHasASharePointCredential()
    {
        IConfigurationSection azureAd = _f.ServiceProvider.GetRequiredService<IConfiguration>().GetSection("AzureAd");
        IConfigurationSection[] entries = [.. azureAd.GetSection("ClientCredentials").GetChildren()];

        // Each entry is bound the way the SDK binds it, so it counts here exactly when it counts for the app. The
        // messages name the settings, never their values.
        Skip.If(
            entries.Any(entry => entry.Get<CredentialDescription>()?.CredentialType is CredentialType.Certificate or CredentialType.SignedAssertion),
            "the app has a SharePoint credential: AzureAd:ClientCredentials has a certificate or federated identity credential entry");
        Skip.If(
            !string.IsNullOrWhiteSpace(azureAd["ClientId"]) && entries.Length == 0,
            "the app has a SharePoint credential: AzureAd:ClientId is set with no AzureAd:ClientCredentials, so the SDK uses managed identity");
    }

    /// <summary>
    /// A personal Teams chat message to the bot carrying a file the way a bot turn does: a <c>downloadUrl</c>, no agentic IDs
    /// on the recipient, and the tenant on the conversation, where the app reads it. With no <c>downloadUrl</c>, the file
    /// has only the <c>contentUrl</c>.
    /// </summary>
    private static MessageActivity BotTurnWith(Uri? downloadUrl = null, Uri? contentUrl = null)
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message, ChannelId = "msteams" };

        core.Properties["attachments"] = JsonSerializer.SerializeToElement<IList<TeamsAttachment>>(
        [
            new TeamsAttachment
            {
                ContentType = AttachmentContentType.FileDownloadInfo,
                ContentUrl = contentUrl,
                Name = "integration-file.txt",
                Content = downloadUrl is null
                    ? new { uniqueId = "integration-file", fileType = "txt" }
                    : (object)new { downloadUrl, uniqueId = "integration-file", fileType = "txt" },
            }
        ]);

        Conversation conversation = new("integration-conversation");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement("personal");
        conversation.Properties["tenantId"] = JsonSerializer.SerializeToElement("tenant-id");
        core.Conversation = conversation;

        core.Recipient = new ChannelAccount { Id = "integration-bot", Name = "Integration Bot" };

        return MessageActivity.FromActivity(core);
    }

    /// <summary>
    /// The turn's one file, listed through <c>ctx.Files</c>.
    /// <para>Not <c>Assert.Single</c>, whose failure message would print each file with its download URL.</para>
    /// </summary>
    private static async Task<IncomingFile> OnlyFileAsync(Context<MessageActivity> context)
    {
        IList<IncomingFile> files = await context.Files.ListAsync();
        Assert.True(files.Count == 1, $"expected the turn's one file to be listed, got {files.Count}");

        return files[0];
    }

    /// <summary>
    /// On a bot turn whose app has no SharePoint credential, a download URL that isn't pre-authorized stops before
    /// anything is sent.
    /// <para>The file goes through <c>ctx.Files</c> on the app the hosting extensions build, so this covers the app's
    /// own credential selection rather than a credential the test hands in. The <c>.invalid</c> host never resolves,
    /// so if the request were sent the test would see the HTTP client's name-resolution error instead.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task BotTurnWithNoSharePointCredential_StopsWithoutSendingAnything_WhenTheDownloadUrlIsNotPreAuthorized()
    {
        SkipIfTheAppHasASharePointCredential();

        Uri notPreAuthorized = new("https://files.invalid/personal/report.docx");
        Context<MessageActivity> context = new(App, BotTurnWith(notPreAuthorized));

        IncomingFile file = await OnlyFileAsync(context);
        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => file.DownloadAsync());

        Assert.Equal(FileSharePointTokenReason.NoCredential, error.Reason);
        Assert.Equal("cannot download file: the bot has no certificate, federated identity credential or managed identity for downloads", error.Message);
        _output.WriteLine($"a bot turn with no SharePoint credential stopped before the request: {error.Reason}");
    }

    /// <summary>
    /// On a bot turn whose app has no SharePoint credential, a pre-authorized download URL is still fetched, without a
    /// token.
    /// <para>With no SharePoint credential, the app requests no token. Graph serves <c>$metadata</c> without
    /// authentication and ignores the query parameter that makes the URL pre-authorized, so it stands in for one.</para>
    /// </summary>
    [SkippableFact(Timeout = 30000)]
    [Trait("Category", "Files")]
    public async Task BotTurnWithNoSharePointCredential_FetchesAPreAuthorizedDownloadUrlWithoutAToken()
    {
        SkipIfTheAppHasASharePointCredential();

        Uri preAuthorized = new("https://graph.microsoft.com/v1.0/$metadata?tempauth=not-a-real-tempauth");
        Context<MessageActivity> context = new(App, BotTurnWith(preAuthorized));

        IncomingFile file = await OnlyFileAsync(context);
        await using Stream stream = await file.StreamAsync();

        // A prefix is enough to show the bytes arrived.
        byte[] head = new byte[64];
        int read = await stream.ReadAsync(head, CancellationToken.None);

        Assert.True(read > 0);
        _output.WriteLine($"a bot turn with no SharePoint credential read {read} bytes from a pre-authorized download URL");
    }

    #endregion
}
