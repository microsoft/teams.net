// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Microsoft.Teams.Core.Hosting;

/// <summary>
/// The SharePoint options still gave a token issued for a client secret after skipping the cache, so it isn't sent. SharePoint doesn't support tokens issued for a client secret for file downloads.
/// The file helpers turn it into their own error, so it never reaches a bot.
/// </summary>
[SuppressMessage("Design", "CA1064:Exceptions should be public",
    Justification = "Thrown only to the file helpers in Microsoft.Teams.Apps, which see it through InternalsVisibleTo and map it to a public FileException.")]
internal sealed class SharePointClientSecretTokenException : InvalidOperationException
{
    private const string DefaultMessage =
        "The SharePoint token was issued for a client secret, which SharePoint doesn't support for file downloads, so it wasn't sent. Configure a certificate, a federated identity credential or a managed identity for the bot.";

    public SharePointClientSecretTokenException()
        : base(DefaultMessage)
    {
    }

    public SharePointClientSecretTokenException(string message)
        : base(message)
    {
    }

    public SharePointClientSecretTokenException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
