// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps.Schema;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// Accessor for the uploaded files and inline images on the current inbound activity, exposed as <c>ctx.Files</c>. Reads the files attached to the current inbound activity and exposes them as lazy <see cref="IncomingFile"/> handles.
/// "Files" is a filter over the raw <c>ctx.Activity.Attachments</c> list.
/// <list type="bullet">
/// <item><description>Uploaded files arrive with <c>ContentType</c> set to <c>file.download.info</c> and file metadata rather than the attachment's bytes themselves.
/// The metadata names where the bytes live: a <c>downloadUrl</c>, a <c>contentUrl</c> that locates the item so Graph can resolve it, or both.
/// On an agentic user's turn a file is read through Graph, by the sharing link in its <c>downloadUrl</c> when there is one and otherwise by its <c>contentUrl</c>.
/// Reading a file through its sharing link adds the agentic user to the people the link gives access to, with the access the link grants (which can include edit), until the file's owner removes it.
/// On any other turn it is read from its <c>downloadUrl</c>, which is required.
/// What matters is how the content arrived, not its MIME type, so any file type (pdf, docx, png, etc.) sent as an uploaded file is listed.</description></item>
/// <item><description>Images pasted inline into the message are included, with <see cref="IncomingFile.AttachmentStyle"/> set to <see cref="AttachmentStyle.InlineImage"/>.
/// An inline image not hosted on the activity's service URL is skipped with a warning.
/// See <see cref="Files.AttachmentStyle"/> for image formats that cannot be downloaded.</description></item>
/// </list>
/// <para>This accessor maps each listed attachment to an <see cref="IncomingFile"/>, and skips other <c>Attachments</c> content (adaptive cards, mentions, etc.) and malformed file entries, never throwing.
/// For each file returned, the original wire attachment (metadata) is retained on <see cref="IncomingFile.Raw"/>.
/// A malformed or non-file attachment is reachable only through the raw <c>Activity.Attachments</c> list.</para>
/// </summary>
public sealed class FilesAccessor
{
    private readonly TeamsActivity _activity;
    private readonly ILogger _logger;
    private readonly FileDownloader _downloader;
    private readonly GraphCredential? _credential;
    private readonly BotApiCredential? _botApiCredential;
    private readonly SharePointCredential? _sharePointCredential;

    /// <summary>Initializes a new instance of the <see cref="FilesAccessor"/> class for the given inbound activity.</summary>
    /// <param name="activity">The inbound activity whose attachments are read.</param>
    /// <param name="logger">Logger used to leave a breadcrumb when a file attachment is skipped.</param>
    /// <param name="downloader">Opens byte streams for the files this accessor hands out.</param>
    /// <param name="credential">Identity used to read files through Graph, resolved at fetch time. On an agentic user's turn files are always read this way.</param>
    /// <param name="botApiCredential">Bot API credential for reading inline images, resolved at fetch time.</param>
    /// <param name="sharePointCredential">SharePoint credential for a personal file's download URL, resolved at fetch time: the bot's on a bot turn, or the agentic app instance's own on an agentic app instance's turn. Absent on an agentic user's turn, or when the recipient has an agentic ID but no agentic app ID.</param>
    internal FilesAccessor(TeamsActivity activity, ILogger logger, FileDownloader downloader, GraphCredential? credential = null, BotApiCredential? botApiCredential = null, SharePointCredential? sharePointCredential = null)
    {
        _activity = activity;
        _logger = logger;
        _downloader = downloader;
        _credential = credential;
        _botApiCredential = botApiCredential;
        _sharePointCredential = sharePointCredential;
    }

    /// <summary>
    /// The files attached to the current inbound activity. Async because later scopes hydrate through Graph; the personal path resolves synchronously from the activity but keeps the async signature so the shape never breaks.
    /// <para>Returns uploaded files and inline images, and makes no network requests.
    /// Filter by attachment style using the <see cref="FileListOptions.AttachmentStyle"/> option.</para>
    /// </summary>
    /// <param name="cancellationToken">A token to cancel hydration once later scopes fetch through Graph.</param>
    public Task<IList<IncomingFile>> ListAsync(CancellationToken cancellationToken = default)
        => ListCoreAsync(attachmentStyle: null, cancellationToken);

    /// <inheritdoc cref="ListAsync(CancellationToken)"/>
    /// <param name="options">Filters applied to the listed files.</param>
    /// <param name="cancellationToken">A token to cancel hydration once later scopes fetch through Graph.</param>
    public Task<IList<IncomingFile>> ListAsync(FileListOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ListCoreAsync(options.AttachmentStyle, cancellationToken);
    }

    private Task<IList<IncomingFile>> ListCoreAsync(AttachmentStyle? attachmentStyle, CancellationToken cancellationToken)
    {
        // The personal path resolves synchronously, so honor the token up front rather than accepting one that does nothing. Returns a canceled task instead of throwing synchronously, so the exception surfaces at the await like any other async method.
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IList<IncomingFile>>(cancellationToken);
        }

        // Uploaded files only ride on inbound message activities so we validate the shape and return an empty list rather than throwing.
        if (_activity is not MessageActivity message)
        {
            return Task.FromResult<IList<IncomingFile>>([]);
        }

        IList<TeamsAttachment> attachments = message.Attachments ?? [];
        ConversationType scope = DetectScope();
        Dictionary<string, string> hints = attachmentStyle == AttachmentStyle.File ? new(StringComparer.Ordinal) : InlineImageHints(attachments);

        List<IncomingFile> files = [];

        for (int index = 0; index < attachments.Count; index++)
        {
            TeamsAttachment attachment = attachments[index];
            string? imageId = InlineImageId(attachment);

            // Checked before mapping, so an attachment of the excluded style is never mapped and never logs a warning.
            if (attachmentStyle is not null && attachmentStyle != (imageId is null ? AttachmentStyle.File : AttachmentStyle.InlineImage))
            {
                continue;
            }

            IncomingFile? file = imageId is null ? ToIncomingFile(attachment, index, scope) : ToInlineImage(attachment, imageId, index, scope, hints);

            if (file is not null)
            {
                files.Add(file);
            }
        }

        return Task.FromResult<IList<IncomingFile>>(files);
    }

    /// <summary>
    /// Convenience: the first listed file/inline image, or <c>null</c> when none. Sugar over <see cref="ListAsync(CancellationToken)"/>[0]; shares <see cref="ListAsync(CancellationToken)"/>'s resolution so it stays correct when later scopes hydrate through Graph.
    /// Filter by attachment style using the <see cref="FileListOptions.AttachmentStyle"/> option.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel hydration once later scopes fetch through Graph.</param>
    public async Task<IncomingFile?> FirstAsync(CancellationToken cancellationToken = default)
    {
        IList<IncomingFile> files = await ListAsync(cancellationToken).ConfigureAwait(false);
        return files.Count > 0 ? files[0] : null;
    }

    /// <inheritdoc cref="FirstAsync(CancellationToken)"/>
    /// <param name="options">Filters applied to the listed files.</param>
    /// <param name="cancellationToken">A token to cancel hydration once later scopes fetch through Graph.</param>
    public async Task<IncomingFile?> FirstAsync(FileListOptions options, CancellationToken cancellationToken = default)
    {
        IList<IncomingFile> files = await ListAsync(options, cancellationToken).ConfigureAwait(false);
        return files.Count > 0 ? files[0] : null;
    }

    /// <summary>Derive the conversation scope from the inbound activity.</summary>
    private ConversationType DetectScope()
        => _activity.Conversation?.ConversationType ?? ConversationType.Personal;

    /// <summary>
    /// Format hints for inline images, keyed by attachment id, read from the message's HTML attachments.
    /// </summary>
    private Dictionary<string, string> InlineImageHints(IList<TeamsAttachment> attachments)
    {
        Dictionary<string, string> hints = new(StringComparer.Ordinal);

        foreach (TeamsAttachment attachment in attachments)
        {
            string? html = attachment.Content switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null,
            };

            if (attachment.ContentType?.Value != "text/html" || html is null)
            {
                continue;
            }

            try
            {
                foreach (KeyValuePair<string, string> hint in InlineImage.ParseInlineImageHints(html))
                {
                    hints[hint.Key] = hint.Value;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A hint only names the format, so an HTML body too slow to parse leaves its images typed from their content type instead.
                _logger.LogDebug("files: skipping inline image format hints; the HTML attachment took too long to parse");
            }
        }

        return hints;
    }

    /// <summary>The inline image id when an attachment is an image pasted inline (an <c>image/*</c> attachment located at a Bot API inline image path), otherwise <c>null</c>.</summary>
    private static string? InlineImageId(TeamsAttachment attachment)
        => attachment.ContentType?.Value is string contentType && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? InlineImage.InlineImageId(attachment.ContentUrl)
            : null;

    /// <summary>
    /// Map an inline image attachment to an <see cref="IncomingFile"/>, or <c>null</c> when its location is not on the activity's service URL.
    /// </summary>
    private IncomingFile? ToInlineImage(TeamsAttachment attachment, string id, int index, ConversationType scope, Dictionary<string, string> hints)
    {
        Uri contentUrl = attachment.ContentUrl!;

        if (!IsOnServiceUrl(contentUrl))
        {
            _logger.LogWarning(
                "files: skipping inline image attachment at index {Index}; its location is not on the activity's service URL",
                index);
            return null;
        }

        // Typed from the HTML format hint, or from the attachment's content type when there is no hint.
        InlineImageFormat? format = hints.TryGetValue(id, out string? hint)
            ? InlineImage.FormatFromHint(hint)
            : InlineImage.FormatFromContentType(attachment.ContentType?.Value);
        string baseName = $"image-{id}";
        (string name, string? extension, string contentType) = InlineImage.InlineImageNaming(baseName, format);

        return new IncomingFile(name, scope, FileSource.BotActivity, _downloader)
        {
            ContentType = contentType,
            Extension = extension,
            AttachmentStyle = AttachmentStyle.InlineImage,
            ContentUrl = contentUrl,
            Raw = attachment,
            InlineImageBaseName = baseName,
            BotApiCredential = _botApiCredential,
        };
    }

    /// <summary>
    /// Whether a URL is under the activity's service URL over https.
    /// The download path applies the same check through <see cref="BotApiCredential.ServiceUrl"/>, while this one lets listing skip and warn.
    /// </summary>
    private bool IsOnServiceUrl(Uri url)
        => FileDownloader.IsUnderServiceUrl(url, _activity.ServiceUrl);

    /// <summary>Map a single activity attachment to an <see cref="IncomingFile"/>, or <c>null</c> when the attachment is not an uploaded file or is malformed. Never throws: unusable attachments are skipped so one bad entry cannot drop the rest.</summary>
    private IncomingFile? ToIncomingFile(TeamsAttachment attachment, int index, ConversationType scope)
    {
        // Not an uploaded file (card, mention, adaptive card, etc.). Silently ignored. Null-safe: a null ContentType is simply not a match, so a malformed attachment is skipped rather than throwing.
        if (attachment.ContentType != AttachmentContentType.FileDownloadInfo)
        {
            return null;
        }

        FileDownloadInfo? content = AsFileDownloadInfo(attachment.Content);
        Uri? downloadUrl = content?.DownloadUrl;
        Uri? contentUrl = attachment.ContentUrl;
        string? name = attachment.Name;

        // An agentic user's turn reads files through Graph, and needs their `contentUrl`, so a file is listed only where `FileDownloader.IsGraphRouteOpen` allows: the dispatcher applies the same check, so a handle surfaced here cannot then fail at `DownloadAsync()` on scope.
        // Content that failed to parse is skipped: it is a broken attachment, and resolving it would spend a Graph credential on a payload the SDK has already judged untrustworthy.
        // Any other turn reads a file from its `downloadUrl`, so a file without one is skipped. That branch keeps its existing scope behavior.
        bool agenticUserTurn = _credential?.Actor == FileActor.AgenticUser;
        bool hasLocator = downloadUrl is not null || contentUrl is not null;
        bool canFetch = agenticUserTurn
            ? content is not null && contentUrl is not null && FileDownloader.IsGraphRouteOpen(scope)
            : downloadUrl is not null;

        if (!canFetch || string.IsNullOrEmpty(name))
        {
            // Split by cause: a malformed attachment is a real defect, while an out-of-scope file is expected noise.
            if (string.IsNullOrEmpty(name) || !hasLocator)
            {
                _logger.LogWarning(
                    "files: skipping file.download.info attachment at index {Index}; missing {Missing}",
                    index,
                    string.IsNullOrEmpty(name) ? "name" : "a download or content URL");
            }
            else
            {
                _logger.LogDebug(
                    "files: skipping file.download.info attachment at index {Index}; it has no URL this turn can read it from, or '{Scope}' scope files are not fetchable yet",
                    index,
                    scope.Value);
            }

            return null;
        }

        return new IncomingFile(name, scope, FileSource.BotActivity, _downloader)
        {
            UniqueId = content?.UniqueId,
            // `fileType` is the platform-supplied extension (e.g. `pdf`); left null when the wire omits it, matching how peer SDKs surface it.
            Extension = content?.FileType,
            AttachmentStyle = AttachmentStyle.File,
            // Browsable link to the file in OneDrive/SharePoint. Not directly fetchable like `downloadUrl`, but it is the locator a Graph `/shares` resolution keys off.
            ContentUrl = contentUrl,
            Raw = attachment,
            DownloadUrl = downloadUrl,
            TenantId = content?.TenantId,
            Credential = _credential,
            SharePointCredential = _sharePointCredential,
            TeamsTurn = FilesCredential.IsTeamsChannel(_activity.ChannelId),
        };
    }

    /// <summary>
    /// Coerce an attachment's <c>Content</c> (already-typed, a <see cref="JsonElement"/> from the wire, or another object) into a <see cref="FileDownloadInfo"/>. Returns <c>null</c> on malformed content so the caller can skip it rather than throw.
    /// </summary>
    private static FileDownloadInfo? AsFileDownloadInfo(object? content)
    {
        try
        {
            return content switch
            {
                null => null,
                FileDownloadInfo info => info,
                JsonElement element => DeserializeDroppingWrongTypedFields(element),
                _ => AsFileDownloadInfo(JsonSerializer.SerializeToElement(content)),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deserialize a <see cref="FileDownloadInfo"/>, ignoring any property the wire sent with a non-string value, and a <c>downloadUrl</c> that isn't a URI.
    /// <para>Every field on this payload is a string, so a wrong-typed one is malformed data rather than a shape to honour. Deserializing the object whole would throw on it and discard the rest, and <c>UniqueId</c> and <c>FileType</c> are metadata: losing a usable <c>DownloadUrl</c> alongside one of them would leave a bot's file with nothing to read it from. Filtering rather than reading each property by hand keeps the model's own attribute mapping.</para>
    /// </summary>
    private static FileDownloadInfo? DeserializeDroppingWrongTypedFields(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return element.Deserialize<FileDownloadInfo>();
        }

        Dictionary<string, JsonElement> narrowed = [];

        foreach (JsonProperty property in element.EnumerateObject())
        {
            // A downloadUrl the Uri type can't hold would fail the whole payload, so it's dropped and the file is read without it.
            if (property.Name == "downloadUrl"
                && property.Value.ValueKind == JsonValueKind.String
                && !Uri.TryCreate(property.Value.GetString(), UriKind.RelativeOrAbsolute, out _))
            {
                continue;
            }

            if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            {
                narrowed[property.Name] = property.Value;
            }
        }

        return JsonSerializer.SerializeToElement(narrowed).Deserialize<FileDownloadInfo>();
    }
}
