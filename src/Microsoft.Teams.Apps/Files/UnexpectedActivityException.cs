// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// An agentic user's turn whose recipient is missing its agentic app ID or agentic user ID, so no token was requested.
/// The file helpers turn it into a <see cref="FileCredentialException"/> that says it's an unexpected activity, so it never reaches a bot.
/// </summary>
[SuppressMessage("Design", "CA1064:Exceptions should be public",
    Justification = "Thrown only to the file helpers, which map it to a public FileCredentialException.")]
internal sealed class UnexpectedActivityException : InvalidOperationException
{
    public UnexpectedActivityException()
    {
    }

    public UnexpectedActivityException(string message)
        : base(message)
    {
    }

    public UnexpectedActivityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
