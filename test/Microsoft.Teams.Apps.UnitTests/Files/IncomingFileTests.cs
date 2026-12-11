// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;

namespace Microsoft.Teams.Apps.UnitTests.Files;

public class IncomingFileTests
{
    // Already expired, so a 401 or 403 reads as an expired URL.
    private const string DownloadUrl = "https://download.example/notes.txt?tempauth=" + PreAuthorizedGrants.Expired;

    // Hands back the enqueued responses in call order and records the URLs it saw.
    private sealed class SequenceHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public List<Uri?> Calls { get; } = [];

        public SequenceHttpMessageHandler Enqueue(HttpResponseMessage response)
        {
            _responses.Enqueue(response);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri);
            HttpResponseMessage response = _responses.Count > 0
                ? _responses.Dequeue()
                : new HttpResponseMessage(HttpStatusCode.OK);
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Body(string text, string? contentType = null)
    {
        ByteArrayContent content = new(Encoding.UTF8.GetBytes(text));

        if (contentType is not null)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Status(HttpStatusCode status, string? reasonPhrase = null)
        => new(status) { ReasonPhrase = reasonPhrase };

    // Records whether the response that produced a stream was disposed, so tests can prove the returned stream still
    // owns the response and releases the connection.
    private sealed class TrackingContent : HttpContent
    {
        private readonly byte[] _bytes;

        public TrackingContent(string text) => _bytes = Encoding.UTF8.GetBytes(text);

        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Stream_DisposingReturnedStream_DisposesResponse()
    {
        TrackingContent content = new("streamed");
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler()
            .Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        IncomingFile file = PersonalFile(handler);

        Stream stream = await file.StreamAsync();
        Assert.False(content.Disposed);

        await stream.DisposeAsync();
        Assert.True(content.Disposed);
    }

    /// <summary>
    /// The response is released when the fetch FAILS, not only when a successful stream is disposed.
    /// <para>The success path is pinned by the test above. This is the path that matters more in practice: expiry and
    /// denial are the headline error modes for this feature, so a failed download is common rather than exceptional.
    /// The release depends on a <c>catch</c> that disposes and rethrows, and a regression that removed it would leak
    /// a connection per failed download while leaving every success test green.</para>
    /// </summary>
    [Fact]
    public async Task Download_ReleasesTheResponse_WhenTheFetchFails()
    {
        TrackingContent content = new("unauthorized");
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler()
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = content });
        IncomingFile file = PersonalFile(handler);

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => file.DownloadAsync());

        Assert.True(content.Disposed);
    }

    /// <summary>
    /// A cancellation token reaches the transport rather than being accepted and dropped.
    /// <para>TypeScript pins this with a dedicated cancellation spec; .NET had no equivalent. The risk here is narrow,
    /// because the cancelling itself is framework behaviour, but "the parameter is threaded all the way down" is
    /// exactly the kind of thing a refactor drops silently: the signature still compiles, and every test that passes
    /// <c>CancellationToken.None</c> stays green.</para>
    /// </summary>
    [Fact]
    public async Task Download_HonoursAnAlreadyCancelledToken()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("never read", "text/plain"));
        IncomingFile file = PersonalFile(handler);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.DownloadAsync(cts.Token));
    }

    private static IncomingFile PersonalFile(SequenceHttpMessageHandler handler, string? contentType = null, string? downloadUrl = DownloadUrl, ConversationType? scope = null)
        => new(
            "notes.txt",
            scope ?? ConversationType.Personal,
            FileSource.BotActivity,
            new FileDownloader(new HttpClient(handler)))
        {
            ContentType = contentType,
            DownloadUrl = downloadUrl is null ? null : new Uri(downloadUrl),
        };

    [Fact]
    public async Task Download_FetchesUrlAndBuffersBytes()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("hello world", "text/plain"));
        IncomingFile file = PersonalFile(handler);

        DownloadedFile downloaded = await file.DownloadAsync();

        Assert.Equal([new Uri(DownloadUrl)], handler.Calls);
        Assert.Equal("hello world", downloaded.Text());
        Assert.Equal("text/plain", downloaded.ContentType);
        Assert.Equal("notes.txt", downloaded.Filename);
        Assert.Equal(new Uri(DownloadUrl), downloaded.SourceUrl);
    }

    [Fact]
    public async Task Download_RefetchesOnEachCall()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler()
            .Enqueue(Body("a"))
            .Enqueue(Body("b"));
        IncomingFile file = PersonalFile(handler);

        Assert.Equal("a", (await file.DownloadAsync()).Text());
        Assert.Equal("b", (await file.DownloadAsync()).Text());
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task Download_FallsBackToFileContentTypeWhenResponseOmitsOne()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("bytes"));
        IncomingFile file = PersonalFile(handler, contentType: "application/pdf");

        Assert.Equal("application/pdf", (await file.DownloadAsync()).ContentType);
    }

    [Fact]
    public async Task Text_DecodesDownloadedBytes()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("hello"));
        IncomingFile file = PersonalFile(handler);

        Assert.Equal("hello", await file.TextAsync());
    }

    [Fact]
    public async Task Download_FirstUnauthorized_ThrowsFirstFetch()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Status(HttpStatusCode.Unauthorized));
        IncomingFile file = PersonalFile(handler);

        FileUrlExpiredException ex = await Assert.ThrowsAsync<FileUrlExpiredException>(() => file.DownloadAsync());
        Assert.Equal(FileUrlExpiredReason.FirstFetch, ex.Reason);
    }

    [Fact]
    public async Task Download_Forbidden_TreatedAsExpired()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Status(HttpStatusCode.Forbidden));
        IncomingFile file = PersonalFile(handler);

        await Assert.ThrowsAsync<FileUrlExpiredException>(() => file.DownloadAsync());
    }

    [Fact]
    public async Task Download_RereadAfterSuccess_ThrowsReread()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler()
            .Enqueue(Body("first read ok"))
            .Enqueue(Status(HttpStatusCode.Unauthorized));
        IncomingFile file = PersonalFile(handler);

        Assert.Equal("first read ok", (await file.DownloadAsync()).Text());

        FileUrlExpiredException ex = await Assert.ThrowsAsync<FileUrlExpiredException>(() => file.DownloadAsync());
        Assert.Equal(FileUrlExpiredReason.Reread, ex.Reason);
    }

    [Fact]
    public async Task Stream_ReturnsRawBodyStream()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("streamed"));
        IncomingFile file = PersonalFile(handler);

        await using Stream stream = await file.StreamAsync();
        using StreamReader reader = new(stream);

        Assert.Equal("streamed", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Download_UnsupportedScope_Throws()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("unused"));
        IncomingFile file = PersonalFile(handler, scope: ConversationType.GroupChat);

        FileScopeNotSupportedException ex = await Assert.ThrowsAsync<FileScopeNotSupportedException>(() => file.DownloadAsync());
        Assert.Equal(ConversationType.GroupChat, ex.Scope);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Download_NoDownloadUrl_Throws()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("unused"));
        IncomingFile file = PersonalFile(handler, downloadUrl: null);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => file.DownloadAsync());
        Assert.Contains("no download URL", ex.Message);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Download_NonHttpsDownloadUrl_Throws()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("unused"));
        IncomingFile file = PersonalFile(handler, downloadUrl: "http://download.example/notes.txt");

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => file.DownloadAsync());
        Assert.Contains("must use https", ex.Message);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Download_NonAuthError_Throws()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Status(HttpStatusCode.InternalServerError, "Server Error"));
        IncomingFile file = PersonalFile(handler);

        FileDownloadException ex = await Assert.ThrowsAsync<FileDownloadException>(() => file.DownloadAsync());

        // Still an HttpRequestException with its status, as the release threw, so an existing catch keeps matching.
        Assert.IsAssignableFrom<HttpRequestException>(ex);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Equal(FileDownloadReason.Failed, ex.Reason);
        Assert.Equal("cannot download file: the request failed (status 500).", ex.Message);
    }

    [Fact]
    public async Task SaveAs_StreamsBytesToLocalFile()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("saved contents"));
        IncomingFile file = PersonalFile(handler);
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await file.SaveAsAsync(path);
            Assert.Equal("saved contents", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DownloadedFile_SaveAs_WritesSnapshotWithoutRefetching()
    {
        SequenceHttpMessageHandler handler = new SequenceHttpMessageHandler().Enqueue(Body("snapshot bytes"));
        DownloadedFile downloaded = await PersonalFile(handler).DownloadAsync();
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            await downloaded.SaveAsAsync(path);
            Assert.Equal("snapshot bytes", await File.ReadAllTextAsync(path));
            Assert.Single(handler.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AttachmentStyle_DefaultsToFile_WhenNotGiven()
    {
        Assert.Equal(AttachmentStyle.File, PersonalFile(new SequenceHttpMessageHandler()).AttachmentStyle);
    }
}
