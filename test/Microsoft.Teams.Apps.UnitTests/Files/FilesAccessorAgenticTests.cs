// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// Which uploaded files are listed, and how they are read, on each kind of turn.
/// On an agentic user's turn a file is read through Graph, by its sharing link when the card has one and otherwise by its <c>contentUrl</c>, in <c>personal</c>, <c>groupChat</c> and <c>channel</c>.
/// On any other turn it is read from its <c>downloadUrl</c>, so a file without one is not listed.
/// </summary>
public class FilesAccessorAgenticTests
{
    private static readonly NullLogger Log = NullLogger.Instance;

    // For tests that only exercise attachment mapping, never a download, so the client is never used.
    private static readonly FileDownloader Downloader = new(new HttpClient());

    private const string ContentUrl = "https://contoso.sharepoint.com/personal/a/Documents/report.pdf";

    private const string DownloadUrl = "https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1&tempauth=not-a-real-tempauth";
    private const string SharingLink = "https://contoso-my.sharepoint.com/:b:/g/personal/a/EaBcDeF?e=xYz12";

    private static readonly GraphCredential AppCredential = new(FileActor.App, _ => Task.FromResult<string?>("app-token"));

    private static readonly GraphCredential AgenticCredential = new(FileActor.AgenticUser, _ => Task.FromResult<string?>("agent-token"));

    /// <summary>Records the URL of every request, and answers each with a small body.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri?> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("bytes") });
        }
    }

    /// <summary>An uploaded file with a browsable <c>contentUrl</c>. Its <c>content</c> carries no <c>downloadUrl</c> unless one is passed.</summary>
    private static TeamsAttachment AgenticAttachment(
        string? name = "report.pdf",
        string? contentUrl = ContentUrl,
        FileDownloadInfo? content = null)
        => new()
        {
            ContentType = AttachmentContentType.FileDownloadInfo,
            ContentUrl = contentUrl is null ? null : new Uri(contentUrl),
            Name = name,
            Content = (object?)content ?? new { uniqueId = "odsp-unique-id", fileType = "pdf" },
        };

    private static FileDownloadInfo WithDownloadUrl() => new() { DownloadUrl = new Uri(DownloadUrl), UniqueId = "odsp-unique-id", FileType = "pdf" };
    private static FileDownloadInfo WithSharingLink() => new() { DownloadUrl = new Uri(SharingLink), UniqueId = "odsp-unique-id", FileType = "pdf" };

    private static MessageActivity ActivityWith(IList<TeamsAttachment> attachments, string conversationType = "personal", string? channelId = null)
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message, ChannelId = channelId };
        core.Properties["attachments"] = JsonSerializer.SerializeToElement(attachments);

        Conversation conversation = new("conv-1");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement(conversationType);
        core.Conversation = conversation;

        return MessageActivity.FromActivity(core);
    }

    // ==================== an agentic user's turn ====================

    [Theory]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task ListsAFileWithOnlyAContentUrl_OnAnAgenticUserTurn(string scope)
    {
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], scope), Log, Downloader, AgenticCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal("report.pdf", file.Name);
        Assert.Equal(new ConversationType(scope), file.Scope);
        Assert.Equal(new Uri(ContentUrl), file.ContentUrl);
        Assert.Equal("odsp-unique-id", file.UniqueId);
        Assert.Equal("pdf", file.Extension);
    }

    private static string GraphRead(string sharingUrl) => $"https://graph.microsoft.com/v1.0/shares/{GraphShare.EncodeSharingUrl(sharingUrl)}/driveItem/content";

    private const string RedactedLinkRead = "https://graph.microsoft.com/v1.0/shares/u!redacted/driveItem/content";

    /// <summary>On an agentic user's turn, a card with a sharing link is read through it, and the source URL hides the encoded link.</summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task ReadsTheSharingLink_AndRedactsItInTheSourceUrl_OnAnAgenticUserTurn(string scope)
    {
        RecordingHandler handler = new();
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: WithSharingLink())], scope), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        DownloadedFile downloaded = await file.DownloadAsync();

        Assert.Equal(GraphRead(SharingLink), Assert.Single(handler.Calls)!.OriginalString);
        Assert.Equal(RedactedLinkRead, downloaded.SourceUrl.OriginalString);
    }

    /// <summary>
    /// A card's <c>downloadUrl</c> is a sharing link only when, after trimming ASCII whitespace, it starts with <c>https://</c> in any letter case.
    /// The link is encoded as trimmed. Anything else reads <c>contentUrl</c>, with its real address as the source URL.
    /// </summary>
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(" https://contoso.sharepoint.com/:w:/s/abc ", "https://contoso.sharepoint.com/:w:/s/abc")]
    [InlineData("\v\thttps://contoso.sharepoint.com/:w:/s/abc\r\n", "https://contoso.sharepoint.com/:w:/s/abc")]
    [InlineData("HTTPS://contoso.sharepoint.com/:w:/s/abc", "HTTPS://contoso.sharepoint.com/:w:/s/abc")]
    [InlineData("http://contoso.sharepoint.com/:w:/s/abc", null)]
    [InlineData("/relative/abc", null)]
    [InlineData("\u00a0https://contoso.sharepoint.com/:w:/s/abc", null)]
    [InlineData("\fhttps://", null)]
    public async Task DecidesTheSharingLink_FromTheRawDownloadUrl_OnAnAgenticUserTurn(string downloadUrl, string? link)
    {
        RecordingHandler handler = new();
        TeamsAttachment attachment = RawContentAttachment(new { downloadUrl, uniqueId = "odsp-unique-id", fileType = "pdf" });
        FilesAccessor accessor = new(ActivityWith([attachment]), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        DownloadedFile downloaded = await Assert.Single(await accessor.ListAsync()).DownloadAsync();

        Assert.Equal(GraphRead(link ?? ContentUrl), Assert.Single(handler.Calls)!.OriginalString);
        Assert.Equal(link is null ? GraphRead(ContentUrl) : RedactedLinkRead, downloaded.SourceUrl.OriginalString);
    }

    /// <summary>
    /// A card that names a tenant is a bot's file card, so it reads <c>contentUrl</c> with no link request.
    /// The tenant is trimmed of ASCII whitespace only, so a no-break space still names one.
    /// </summary>
    [Theory]
    [InlineData("file-tenant", false)]
    [InlineData("file-tenant", false, "personal")]
    [InlineData("file-tenant", false, "channel")]
    [InlineData("\u00a0", false)]
    [InlineData(" \t", true)]
    [InlineData("", true)]
    public async Task SkipsTheSharingLink_ForACardThatNamesATenant_OnAnAgenticUserTurn(string tenantId, bool readsTheLink, string scope = "groupChat")
    {
        RecordingHandler handler = new();
        TeamsAttachment attachment = RawContentAttachment(new { downloadUrl = SharingLink, tenantId, uniqueId = "odsp-unique-id", fileType = "pdf" });
        FilesAccessor accessor = new(ActivityWith([attachment], scope), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        await Assert.Single(await accessor.ListAsync()).DownloadAsync();

        Assert.Equal(GraphRead(readsTheLink ? SharingLink : ContentUrl), Assert.Single(handler.Calls)!.OriginalString);
    }

    /// <summary>A card's raw <c>downloadUrl</c> is checked for <c>tempauth</c> after it's trimmed, so a padded bot URL still reads <c>contentUrl</c> with no link request.</summary>
    [Fact]
    public async Task SkipsTheSharingLink_ForAPaddedDownloadUrlThatCarriesTempauth_OnAnAgenticUserTurn()
    {
        RecordingHandler handler = new();
        TeamsAttachment attachment = RawContentAttachment(new { downloadUrl = "\t https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?tempauth=not-a-real-tempauth ", uniqueId = "odsp-unique-id", fileType = "pdf" });
        FilesAccessor accessor = new(ActivityWith([attachment]), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        await Assert.Single(await accessor.ListAsync()).DownloadAsync();

        Assert.Equal(GraphRead(ContentUrl), Assert.Single(handler.Calls)!.OriginalString);
    }

    /// <summary>
    /// A bot's file card on an agentic user's turn that names no tenant and carries no <c>tempauth</c> has a <c>downloadUrl</c> Graph refuses as a sharing link, so the file is read through its <c>contentUrl</c> instead.
    /// </summary>
    [Fact]
    public async Task FallsBackToTheContentUrl_ForABotsFileCardWithNoTenant_OnAnAgenticUserTurn()
    {
        string botDownloadUrl = "https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1";
        List<Uri?> calls = [];
        RefusingLinkHandler handler = new(GraphRead(botDownloadUrl), calls);
        TeamsAttachment attachment = RawContentAttachment(new { downloadUrl = botDownloadUrl, uniqueId = "odsp-unique-id", fileType = "pdf" });
        FilesAccessor accessor = new(ActivityWith([attachment]), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        DownloadedFile downloaded = await Assert.Single(await accessor.ListAsync()).DownloadAsync();

        Assert.Equal([GraphRead(botDownloadUrl), GraphRead(ContentUrl)], calls.Select(c => c!.OriginalString));
        Assert.Equal(GraphRead(ContentUrl), downloaded.SourceUrl.OriginalString);
    }

    /// <summary>Answers the read at <paramref name="refused"/> with a 403, and every other read with bytes.</summary>
    private sealed class RefusingLinkHandler(string refused, List<Uri?> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Add(request.RequestUri);
            return Task.FromResult(request.RequestUri!.OriginalString == refused
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"accessDenied","message":"Access denied."}}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("bytes") });
        }
    }

    /// <summary>
    /// A <c>downloadUrl</c> that isn't a URI is dropped, so on an agentic user's turn the file is still listed, with its metadata, and read through <c>contentUrl</c>.
    /// On a bot's turn the file has nothing to be read from, so it isn't listed.
    /// </summary>
    [Theory]
    [InlineData("https://")]
    [InlineData("HTTPS://")]
    [InlineData("https://a b.com/x")]
    public async Task ReadsContentUrl_ForADownloadUrlThatIsNotAUri_OnAnAgenticUserTurn(string downloadUrl)
    {
        RecordingHandler handler = new();
        TeamsAttachment attachment = RawContentAttachment(new { downloadUrl, uniqueId = "odsp-unique-id", fileType = "pdf" });
        FilesAccessor accessor = new(ActivityWith([attachment]), Log, new FileDownloader(new HttpClient(handler)), AgenticCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        await file.DownloadAsync();

        Assert.Equal("odsp-unique-id", file.UniqueId);
        Assert.Equal("pdf", file.Extension);
        Assert.Equal(GraphRead(ContentUrl), Assert.Single(handler.Calls)!.OriginalString);
        Assert.Empty(await new FilesAccessor(ActivityWith([attachment]), Log, Downloader).ListAsync());
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task SkipsAFileWithNoContentUrl_OnAnAgenticUserTurn(string scope)
    {
        // Graph needs the `contentUrl`, so listing this file would hand out one that can't be downloaded.
        TeamsAttachment attachment = AgenticAttachment(contentUrl: null, content: WithDownloadUrl());

        Assert.Empty(await new FilesAccessor(ActivityWith([attachment], scope), Log, Downloader, AgenticCredential).ListAsync());
    }

    [Fact]
    public async Task SkipsAFileInAScopeItDoesNotRecognize_OnAnAgenticUserTurn()
    {
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: WithDownloadUrl())], "meeting"), Log, Downloader, AgenticCredential);

        Assert.Empty(await accessor.ListAsync());
    }

    // ==================== any other turn ====================

    [Theory]
    [InlineData("personal", false)]
    [InlineData("personal", true)]
    [InlineData("groupChat", false)]
    [InlineData("groupChat", true)]
    [InlineData("channel", false)]
    [InlineData("channel", true)]
    public async Task SkipsAFileWithOnlyAContentUrl_OnABotTurn(string scope, bool withAppCredential)
    {
        // A bot reads a file from its `downloadUrl`. Without one there is nothing it can read, so the file is not listed.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], scope), Log, Downloader, withAppCredential ? AppCredential : null);

        Assert.Empty(await accessor.ListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsAPersonalFileFromItsDownloadUrl_OnABotTurn(bool withAppCredential)
    {
        RecordingHandler handler = new();
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: WithDownloadUrl())]), Log, new FileDownloader(new HttpClient(handler)), withAppCredential ? AppCredential : null);

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        Assert.Equal("bytes", (await file.DownloadAsync()).Text());

        Assert.Equal(new Uri(DownloadUrl), Assert.Single(handler.Calls));
    }

    [Fact]
    public async Task ListsAFileWithOnlyADownloadUrl_OnABotTurn()
    {
        TeamsAttachment attachment = AgenticAttachment(contentUrl: null, content: WithDownloadUrl());

        Assert.Single(await new FilesAccessor(ActivityWith([attachment]), Log, Downloader, AppCredential).ListAsync());
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task ListsADownloadUrlFileOutsidePersonal_ButThrowsTheScopeErrorWithoutARequest_OnABotTurn(string scope)
    {
        // Existing behavior: the `downloadUrl` route keeps its scope gate at download time. This pins a defensive path.
        RecordingHandler handler = new();
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: WithDownloadUrl())], scope), Log, new FileDownloader(new HttpClient(handler)));

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        await Assert.ThrowsAsync<FileScopeNotSupportedException>(() => file.DownloadAsync());

        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ReadsAPersonalFileFromItsDownloadUrl_NotThroughGraph_OnAnAgenticAppInstancesTurn()
    {
        // Only an agentic user reads through Graph. An agentic app instance gets no Graph credential, so its turn reads the `downloadUrl`, as a bot's turn does.
        RecordingHandler handler = new();
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: WithDownloadUrl())]), Log, new FileDownloader(new HttpClient(handler)), credential: null);

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        Assert.Equal("bytes", (await file.DownloadAsync()).Text());

        Assert.Equal(new Uri(DownloadUrl), Assert.Single(handler.Calls));
    }

    [Fact]
    public async Task StopsAsAnUnexpectedActivity_AndSendsNoRequest_WhenTheTurnIsntFromTeams()
    {
        RecordingHandler handler = new();
        FileDownloadInfo content = new() { DownloadUrl = new Uri("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1"), FileType = "pdf" };
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(content: content)], channelId: "webchat"), Log, new FileDownloader(new HttpClient(handler)));

        IncomingFile file = Assert.Single(await accessor.ListAsync());
        FileSharePointTokenException error = await Assert.ThrowsAsync<FileSharePointTokenException>(() => file.DownloadAsync());

        Assert.Equal(FileSharePointTokenReason.UnexpectedActivity, error.Reason);
        Assert.Equal("cannot download file: unexpected activity: not from Teams", error.Message);
        Assert.Empty(handler.Calls);
    }

    // ==================== malformed attachments ====================

    [Fact]
    public async Task SkipsAnAttachmentWithNeitherUrl()
    {
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(contentUrl: null)]), Log, Downloader);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task SkipsAnAttachmentWithNoName()
    {
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment(name: null)]), Log, Downloader);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task DoesNotDropTheRestOfTheListWhenOneEntryIsUnusable()
    {
        FilesAccessor accessor = new(
            ActivityWith([AgenticAttachment(contentUrl: null), AgenticAttachment(content: WithDownloadUrl())]),
            Log,
            Downloader);

        Assert.Single(await accessor.ListAsync());
    }

    [Fact]
    public async Task HandsTheCredentialToEveryFileItSurfaces()
    {
        // The seam the Graph fetch path depends on. Without it every handle would resolve no credential and report NoGraphCredential, which reads like a consent problem rather than a wiring one.
        GraphCredential credential = new(FileActor.AgenticUser, _ => Task.FromResult<string?>("agent-token"));
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()]), Log, Downloader, credential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Same(credential, file.Credential);
    }
    /// <summary>An attachment whose <c>content</c> is raw wire JSON rather than a typed model, which is the only way to express a wrong-typed field.</summary>
    private static TeamsAttachment RawContentAttachment(object content)
        => new()
        {
            ContentType = AttachmentContentType.FileDownloadInfo,
            ContentUrl = new Uri(ContentUrl),
            Name = "report.pdf",
            Content = content,
        };

    [Fact]
    public async Task KeepsThePreauthRouteWhenAMetadataFieldIsWrongTyped()
    {
        // No credential, so the file can only be listed through its `downloadUrl`.
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = "https://download.example/tempauth=abc", uniqueId = 42, fileType = 7 });

        FilesAccessor accessor = new(ActivityWith([attachment], "groupChat"), Log, Downloader);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        // Dropped one at a time rather than taken at face value, which would fail later in the sharing-url encoder.
        Assert.Null(file.UniqueId);
        Assert.Null(file.Extension);
    }

    [Fact]
    public async Task DropsOnlyTheWrongTypedField()
    {
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = "https://download.example/tempauth=abc", uniqueId = "odsp-unique-id", fileType = 7 });

        FilesAccessor accessor = new(ActivityWith([attachment], "groupChat"), Log, Downloader);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal("odsp-unique-id", file.UniqueId);
        Assert.Null(file.Extension);
    }

    [Fact]
    public async Task DoesNotOpenTheGraphRouteWhenTheDownloadUrlIsWrongTyped()
    {
        // A `downloadUrl` the SDK could not use leaves a bot's turn nothing to read, so the file is not listed in any scope.
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = 42, uniqueId = "odsp-unique-id", fileType = "pdf" });

        Assert.Empty(await new FilesAccessor(ActivityWith([attachment], "groupChat"), Log, Downloader).ListAsync());
        Assert.Empty(await new FilesAccessor(ActivityWith([attachment]), Log, Downloader).ListAsync());
    }

    [Fact]
    public async Task DoesNotOpenTheGraphRouteWhenTheDownloadUrlIsNull()
    {
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = (string?)null, uniqueId = "odsp-unique-id", fileType = "pdf" });

        FilesAccessor accessor = new(ActivityWith([attachment]), Log, Downloader);

        Assert.Empty(await accessor.ListAsync());
    }
}
