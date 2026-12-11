// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// The content of a <c>file.download.info</c> attachment, describing an uploaded file received in a personal (1:1) chat. The file is fetched from the short-lived <see cref="DownloadUrl"/>, used as is. The URL may require the bot's app-only SharePoint token, acquired in <see cref="TenantId"/>.
/// </summary>
public class FileDownloadInfo
{
    /// <summary>
    /// Short-lived URL the file can be fetched from, used as is. It may require the bot's app-only SharePoint token for the URL's host, sent in the <c>Authorization</c> header.
    /// </summary>
    [JsonPropertyName("downloadUrl")]
    public Uri? DownloadUrl { get; set; }

    /// <summary>
    /// The tenant to acquire the bot's SharePoint token in when fetching <see cref="DownloadUrl"/>. When absent, the SDK uses the conversation's tenant.
    /// </summary>
    [JsonPropertyName("tenantId")]
    public string? TenantId { get; set; }

    /// <summary>
    /// The ODSP/OneDrive identifier for the file. Useful for correlation, dedup and logging, but not for retrieval:
    /// the Graph fetch resolves bytes from the attachment's <c>contentUrl</c> through <c>/shares</c>, and this value
    /// arrives as a GUID, which is a SharePoint <c>listItemUniqueId</c> shape rather than a Graph <c>driveItem.id</c>.
    /// </summary>
    [JsonPropertyName("uniqueId")]
    public string? UniqueId { get; set; }

    /// <summary>
    /// Type of file (extension, e.g. <c>pdf</c>, <c>docx</c>).
    /// </summary>
    [JsonPropertyName("fileType")]
    public string? FileType { get; set; }

    /// <summary>
    /// A server-assigned version tag identifying this version of the file's contents, for detecting whether the file changed between reads.
    /// Read-only; populated when Teams provides it with the file.
    /// </summary>
    [JsonPropertyName("etag")]
    public string? Etag { get; set; }
}
