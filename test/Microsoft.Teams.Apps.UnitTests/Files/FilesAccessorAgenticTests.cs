// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary> Attachment mapping for a file that arrives with a <c>contentUrl</c> and no <c>downloadUrl</c>, which is the shape the platform sends an Agentic User.</summary>
public class FilesAccessorAgenticTests
{
    private static readonly NullLogger Log = NullLogger.Instance;

    // These tests only exercise attachment mapping, never a download, so the client is never used.
    private static readonly FileDownloader Downloader = new(new HttpClient());

    private const string ContentUrl = "https://contoso.sharepoint.com/personal/a/Documents/report.pdf";

    private static readonly GraphCredential AppCredential = new(FileActor.App, _ => Task.FromResult<string?>("app-token"));

    private static readonly GraphCredential AgenticCredential = new(FileActor.AgenticUser, _ => Task.FromResult<string?>("agent-token"));

    private static readonly GraphCredential AgenticAppInstanceCredential = new(FileActor.AgenticUser, _ => Task.FromResult<string?>(null)) { AgenticAppInstance = true };

    /// <summary>An attachment shaped the way the platform sends one to an Agentic User: a browsable <c>contentUrl</c>, and no <c>downloadUrl</c> anywhere in <c>content</c>.</summary>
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

    private static MessageActivity ActivityWith(IList<TeamsAttachment> attachments, string conversationType = "personal")
    {
        CoreActivity core = new() { Type = TeamsActivityTypes.Message };
        core.Properties["attachments"] = JsonSerializer.SerializeToElement(attachments);

        Conversation conversation = new("conv-1");
        conversation.Properties["conversationType"] = JsonSerializer.SerializeToElement(conversationType);
        core.Conversation = conversation;

        return MessageActivity.FromActivity(core);
    }

    [Fact]
    public async Task SurfacesAContentUrlOnlyAttachmentAsAFile()
    {
        // An Agentic User's attachment carries a `contentUrl` and no `downloadUrl`, so a mapper that requires `downloadUrl` returns an empty ListAsync() for every file in every scope.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()]), Log, Downloader);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal("report.pdf", file.Name);
        Assert.Equal(new Uri(ContentUrl), file.ContentUrl);
        Assert.Equal("odsp-unique-id", file.UniqueId);
        Assert.Equal("pdf", file.Extension);
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task SkipsAContentUrlOnlyAttachmentOutsidePersonalScopeOnATurnWithNoCredential(string scope)
    {
        // The platform's agentic path applies no scope filter, so an agent in a group chat does receive these. Without an agentic user credential the dispatcher refuses them outside `personal`, so surfacing one would put a handle in ListAsync() that then fails at DownloadAsync() with the scope error.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], scope), Log, Downloader);

        Assert.Empty(await accessor.ListAsync());
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task SurfacesAContentUrlOnlyAttachmentInGroupChatAndChannelOnAnAgenticUserTurn(string scope)
    {
        // An @mentioned agent receives these outside `personal`, and Graph reads them as the agent's own identity.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], scope), Log, Downloader, AgenticCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal(new ConversationType(scope), file.Scope);
        Assert.Equal(new Uri(ContentUrl), file.ContentUrl);
    }

    [Theory]
    [InlineData("groupChat")]
    [InlineData("channel")]
    public async Task SkipsAContentUrlOnlyAttachmentInGroupChatAndChannelOnAnAppTurn(string scope)
    {
        // The platform delivers files outside `personal` only to an agentic user, so an app identity keeps the scope gate.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], scope), Log, Downloader, AppCredential);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task SkipsAContentUrlOnlyAttachmentInAScopeItDoesNotRecognizeEvenOnAnAgenticUserTurn()
    {
        // A conversation type the SDK has not seen stays closed, whoever the actor is.
        FilesAccessor accessor = new(ActivityWith([AgenticAttachment()], "meeting"), Log, Downloader, AgenticCredential);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task StillSurfacesADownloadUrlAttachmentOutsidePersonalScope()
    {
        // The scope condition rides on the contentUrl branch only, so ListAsync() still surfaces a pre-authorized `downloadUrl` outside `personal`, and DownloadAsync() throws the scope error. The platform delivers no `downloadUrl` there today, so this pins a defensive path.
        TeamsAttachment attachment = AgenticAttachment(content: new FileDownloadInfo
        {
            DownloadUrl = new Uri("https://download.example/r.pdf?tempauth=abc"),
            FileType = "pdf",
        });

        FilesAccessor accessor = new(ActivityWith([attachment], "groupChat"), Log, Downloader);

        Assert.Single(await accessor.ListAsync());
    }

    [Fact]
    public async Task SkipsAnAttachmentWithOnlyADownloadUrlOnAnAgenticUserTurnWhichDownloadAsyncCouldNotOpen()
    {
        TeamsAttachment attachment = AgenticAttachment(contentUrl: null, content: new FileDownloadInfo
        {
            DownloadUrl = new Uri("https://download.example/r.pdf?tempauth=abc"),
            FileType = "pdf",
        });

        FilesAccessor accessor = new(ActivityWith([attachment]), Log, Downloader, AgenticCredential);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task SurfacesAnAttachmentWithOnlyADownloadUrlOnAnAgenticAppInstanceTurnAsTheBotRuleDoes()
    {
        TeamsAttachment attachment = AgenticAttachment(contentUrl: null, content: new FileDownloadInfo
        {
            DownloadUrl = new Uri("https://download.example/r.pdf?tempauth=abc"),
            FileType = "pdf",
        });

        FilesAccessor accessor = new(ActivityWith([attachment]), Log, Downloader, AgenticAppInstanceCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal(new Uri("https://download.example/r.pdf?tempauth=abc"), file.DownloadUrl);
    }

    [Fact]
    public async Task LogsThatTheFileHasNoContentUrlWhenSkippingItOnAnAgenticUserTurn()
    {
        TeamsAttachment attachment = AgenticAttachment(contentUrl: null, content: new FileDownloadInfo
        {
            DownloadUrl = new Uri("https://download.example/r.pdf?tempauth=abc"),
            FileType = "pdf",
        });
        RecordingLogger log = new();

        Assert.Empty(await new FilesAccessor(ActivityWith([attachment]), log, Downloader, AgenticCredential).ListAsync());

        Assert.Equal("files: skipping file.download.info attachment at index 0; it has no content URL", Assert.Single(log.Messages));
    }

    [Fact]
    public async Task SkipsAnAttachmentCarryingADownloadUrlInAScopeAnAgenticUserTurnDoesNotSupport()
    {
        TeamsAttachment attachment = AgenticAttachment(content: new FileDownloadInfo
        {
            DownloadUrl = new Uri("https://download.example/r.pdf?tempauth=abc"),
            FileType = "pdf",
        });

        FilesAccessor accessor = new(ActivityWith([attachment], "meeting"), Log, Downloader, AgenticCredential);

        Assert.Empty(await accessor.ListAsync());
    }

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
            ActivityWith([AgenticAttachment(contentUrl: null), AgenticAttachment()]),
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

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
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
        // `uniqueId` and `fileType` are metadata. Rejecting the whole `content` over one of them drops the `downloadUrl` beside it, and the file then routes through Graph and fails on a bot holding no Graph credential, reporting a consent problem for what is really bad data.
        // Asserted in a group chat on a turn with no credential, where the Graph route is closed, so a file surfaced here can only have reached the list on its `downloadUrl`.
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
        // On a turn that isn't an agentic user's, a declared `downloadUrl` the SDK could not use is a broken attachment, not the agentic shape, so no route applies in any scope. Falling to Graph here would resolve a payload already judged malformed, and would do it on whichever identity the turn happens to carry.
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = 42, uniqueId = "odsp-unique-id", fileType = "pdf" });

        Assert.Empty(await new FilesAccessor(ActivityWith([attachment], "groupChat"), Log, Downloader).ListAsync());
        Assert.Empty(await new FilesAccessor(ActivityWith([attachment]), Log, Downloader).ListAsync());
    }

    [Fact]
    public async Task SurfacesAnAttachmentWhoseDownloadUrlIsWrongTypedOnAnAgenticUserTurn()
    {
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = 42, uniqueId = "odsp-unique-id", fileType = "pdf" });

        FilesAccessor accessor = new(ActivityWith([attachment], "groupChat"), Log, Downloader, AgenticCredential);

        IncomingFile file = Assert.Single(await accessor.ListAsync());

        Assert.Equal(new Uri(ContentUrl), file.ContentUrl);
    }

    [Fact]
    public async Task SurfacesAnAttachmentOnARoleOnlyAgenticUserTurnAsOnAnAgenticUserIdTurn()
    {
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = 42, uniqueId = "odsp-unique-id", fileType = "pdf" });
        GraphCredential roleOnly = FilesCredential.Select(null, null, _ => Task.FromResult<string?>("app-token"), (_, _) => Task.FromResult<string?>("agent-token"), "agenticUser");

        Assert.Single(await new FilesAccessor(ActivityWith([attachment], "groupChat"), Log, Downloader, AgenticCredential).ListAsync());
        Assert.Single(await new FilesAccessor(ActivityWith([attachment], "groupChat"), Log, Downloader, roleOnly).ListAsync());
    }

    [Fact]
    public async Task DoesNotOpenTheGraphRouteWhenTheDownloadUrlIsNull()
    {
        TeamsAttachment attachment = RawContentAttachment(
            new { downloadUrl = (string?)null, uniqueId = "odsp-unique-id", fileType = "pdf" });

        FilesAccessor accessor = new(ActivityWith([attachment]), Log, Downloader);

        Assert.Empty(await accessor.ListAsync());
    }

    [Fact]
    public async Task OpensTheGraphRouteForContentThatDeclaresNoDownloadUrl()
    {
        // The agentic shape itself, which is the one case the route exists for.
        Assert.Single(await new FilesAccessor(ActivityWith([AgenticAttachment()]), Log, Downloader).ListAsync());
    }

}
