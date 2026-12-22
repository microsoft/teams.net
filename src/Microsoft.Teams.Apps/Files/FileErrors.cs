// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;

using Microsoft.Teams.Apps.Schema;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// Base class for the diagnosable failures on the inbound-file path: an expired URL, a download with no SharePoint token, an unsupported scope, a missing Graph credential, a refused read, and an inline image that was refused or could not be converted.
/// <para>Lets a caller catch those with one <c>catch</c> clause, so a new one can be added without callers changing. Every <c>401</c> or <c>403</c> on a file download is one of these.</para>
/// <para>A transport or service failure the SDK cannot attribute isn't one of these. A request to a download URL, or a read through Graph, that got any other status that isn't a success, such as a <c>404</c>, a <c>429</c>, or a <c>5xx</c>, throws <see cref="FileDownloadException"/>, which derives from <see cref="HttpRequestException"/>, so <c>catch (HttpRequestException)</c> catches it. A network failure surfaces as the HTTP client's own exception, and an inline image's response with another status as an <see cref="HttpRequestException"/>.</para>
/// </summary>
public class FileException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="FileException"/> class.</summary>
    public FileException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileException"/> class with a specified error message.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileException"/> class with a specified error message and inner exception.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>
    /// Names the identity in prose.
    /// Exhaustive on purpose: a new <see cref="FileActor"/> must fail the build here rather than silently inherit the app's wording, which would send that identity's failures to the wrong remedy.
    /// </summary>
#pragma warning disable CS8524
    private protected static string DescribeActor(FileActor? actor) => actor switch
    {
        FileActor.AgenticUser => "the agentic user",
        FileActor.App => "the app",
        null => "the identity used",
    };
#pragma warning restore CS8524
}

/// <summary>
/// The identity a file fetch was attempted as. Reported on <see cref="FileCredentialException"/> and <see cref="FileAccessException"/> so a failure names who was refused, not merely that something was.
/// </summary>
public enum FileActor
{
    /// <summary>The app's own identity, reading with application permissions.</summary>
    App,

    /// <summary>The Agentic User the bot is acting as, reading what was shared with the agent.</summary>
    AgenticUser,

}

/// <summary>
/// Distinguishes the two ways an inbound file's short-lived download URL can be found expired.
/// </summary>
public enum FileUrlExpiredReason
{
    /// <summary>The first fetch came after the URL expired, so no bytes were retrieved. There is no recovery: the SDK does not retry with another identity or read the file through Graph. The file has to be sent again.</summary>
    FirstFetch,

    /// <summary>Edge case. An earlier download succeeded, then a later re-fetch through the same handle lapsed. Avoid it by calling <c>DownloadAsync()</c> once and reusing the returned <see cref="DownloadedFile"/> rather than re-reading the handle.</summary>
    Reread,
}

/// <summary>
/// Raised when an inbound file's short-lived download URL has expired and can no longer fetch bytes.
/// <para>A personal file's short-lived download URL is valid only briefly, and a fetch after it lapses gets a <c>401</c> or <c>403</c>. After a <c>401</c> or <c>403</c> on a download URL, pre-authorized or not, the SDK reads the URL's expiry. When the bot sent no SharePoint token, this is thrown unless the expiry is still in the future. When it sent one, this is thrown only when the expiry has passed. Otherwise <see cref="FileAccessException"/> is thrown instead, with <see cref="FileAccessException.Actor"/> set to <see cref="FileActor.App"/>. A handler that downloads once (and does not keep the handle) should not hit this.</para>
/// <para>A download that couldn't get a SharePoint token for a URL that needs one throws <see cref="FileSharePointTokenException"/> instead, without sending a request.</para>
/// <para><see cref="Reason"/> distinguishes the two cases; see <see cref="FileUrlExpiredReason"/>.</para>
/// </summary>
public class FileUrlExpiredException : FileException
{
    /// <summary>Lets callers branch without string-matching the message. <c>null</c> when the reason was not specified, matching how <see cref="FileScopeNotSupportedException.Scope"/> reports an unknown scope. See <see cref="FileUrlExpiredReason"/>.</summary>
    public FileUrlExpiredReason? Reason { get; }

    /// <summary>Initializes a new instance of the <see cref="FileUrlExpiredException"/> class with the specified reason and a default message.</summary>
    /// <param name="reason">The reason the download URL was found expired.</param>
    public FileUrlExpiredException(FileUrlExpiredReason reason) : this(reason, DefaultMessage(reason))
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileUrlExpiredException"/> class with the specified reason and error message.</summary>
    /// <param name="reason">The reason the download URL was found expired.</param>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileUrlExpiredException(FileUrlExpiredReason reason, string message) : base(message)
    {
        Reason = reason;
    }

    /// <summary>Initializes a new instance of the <see cref="FileUrlExpiredException"/> class. <see cref="Reason"/> is left <c>null</c>.</summary>
    public FileUrlExpiredException() : base("file download URL expired and can no longer fetch bytes")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileUrlExpiredException"/> class with a specified error message. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileUrlExpiredException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileUrlExpiredException"/> class with a specified error message and inner exception. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileUrlExpiredException(string message, Exception innerException) : base(message, innerException)
    {
    }

    private static string DefaultMessage(FileUrlExpiredReason reason)
        => reason == FileUrlExpiredReason.FirstFetch
            ? "file download URL expired before any bytes were fetched. The URL is short-lived and cannot be renewed, so the file has to be sent again. Download on arrival rather than holding the handle."
            : "file download URL expired before a repeat read; reuse a single DownloadedFile from one DownloadAsync() call instead of re-reading the handle";
}

/// <summary>
/// Why a file download had no SharePoint token. See <see cref="FileSharePointTokenException"/>.
/// </summary>
public enum FileSharePointTokenReason
{
    /// <summary>The bot has no certificate, federated identity credential or managed identity for file downloads. SharePoint doesn't support tokens issued for a client secret for file downloads. Also the reason when an obsolete <c>FileDownloader.OpenFileStreamAsync</c> overload is used, because those send no SharePoint token.</summary>
    NoCredential,

    /// <summary>The token request failed or returned no token. The failure is the <see cref="Exception.InnerException"/>. Common causes, though not the only ones, are that the bot's app has no service principal in the file's tenant, or that its certificate, federated identity credential or managed identity is missing, expired or doesn't match.</summary>
    CredentialFailed,

    /// <summary>The only SharePoint token the bot could get was issued for a client secret, which SharePoint doesn't support for file downloads, so it wasn't sent. Configure a certificate, a federated identity credential or a managed identity for the bot.</summary>
    ClientSecretToken,

    /// <summary>The activity isn't one Teams sends: it isn't from Teams, the download URL isn't on SharePoint or OneDrive, there's no tenant ID, or an agentic recipient has no agentic app ID. The message says which.</summary>
    UnexpectedActivity,
}

/// <summary>
/// Raised when a file download couldn't get a SharePoint token and its download URL isn't pre-authorized. No request is sent.
/// <para>Only pre-authorized download URLs are fetched without a token. Any other download URL needs a token, so sending the file again won't help. Fix the cause in <see cref="Reason"/> instead.</para>
/// </summary>
public class FileSharePointTokenException : FileException
{
    /// <summary>Lets callers branch without string-matching the message. <c>null</c> when the reason was not specified. See <see cref="FileSharePointTokenReason"/>.</summary>
    public FileSharePointTokenReason? Reason { get; }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class with the specified reason and a default message.</summary>
    /// <param name="reason">Why the download had no SharePoint token.</param>
    public FileSharePointTokenException(FileSharePointTokenReason reason) : base(DefaultMessage(reason))
    {
        Reason = reason;
    }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class with the specified reason, a default message, and the token request's failure.</summary>
    /// <param name="reason">Why the download had no SharePoint token.</param>
    /// <param name="innerException">The token request's failure.</param>
    public FileSharePointTokenException(FileSharePointTokenReason reason, Exception innerException) : base(DefaultMessage(reason), innerException)
    {
        Reason = reason;
    }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class with the specified reason and a message that says more than the reason's default.</summary>
    /// <param name="reason">Why the download had no SharePoint token.</param>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The token request's failure, or <c>null</c>.</param>
    internal FileSharePointTokenException(FileSharePointTokenReason reason, string message, Exception? innerException) : base(message, innerException!)
    {
        Reason = reason;
    }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class. <see cref="Reason"/> is left <c>null</c>.</summary>
    public FileSharePointTokenException() : base("cannot download file: there's no SharePoint token, and only pre-authorized download URLs are fetched without one, so no request was sent")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class with a specified error message. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileSharePointTokenException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileSharePointTokenException"/> class with a specified error message and inner exception. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileSharePointTokenException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>The message for <see cref="FileSharePointTokenReason.NoCredential"/> when an obsolete overload, which sends no SharePoint token, was used.</summary>
    internal const string ObsoleteOverloadMessage = "cannot download file: this overload sends no SharePoint token; use IncomingFile.DownloadAsync";

    /// <summary>The message for <see cref="FileSharePointTokenReason.UnexpectedActivity"/> with a detail, such as <c>not from Teams</c>.</summary>
    internal static string UnexpectedActivityMessage(string detail) => $"{DefaultMessage(FileSharePointTokenReason.UnexpectedActivity)}: {detail}";

    // Says why. Never the URL, the tenant or a token: telemetry records this message on the download span.
    // CS8524 is suppressed as in FileException.DescribeActor, so a new reason fails the build here rather than falling into a default arm.
#pragma warning disable CS8524
    private static string DefaultMessage(FileSharePointTokenReason reason) => reason switch
    {
        FileSharePointTokenReason.NoCredential => "cannot download file: the bot has no certificate, federated identity credential or managed identity for downloads",
        FileSharePointTokenReason.CredentialFailed => "cannot download file: couldn't get a SharePoint token; see InnerException",
        FileSharePointTokenReason.ClientSecretToken => "cannot download file: the SDK got a client-secret token, which SharePoint doesn't accept for downloads",
        FileSharePointTokenReason.UnexpectedActivity => "cannot download file: unexpected activity",
    };
#pragma warning restore CS8524
}

/// <summary>
/// Why a sent download request failed. See <see cref="FileDownloadException"/>.
/// </summary>
public enum FileDownloadReason
{
    /// <summary><c>404</c>. The file may have been deleted or moved.</summary>
    NotFound,

    /// <summary><c>429</c>, or <c>503</c> with a <c>Retry-After</c> header. <see cref="FileDownloadException.RetryAfter"/> holds the header's value when it was given.</summary>
    Throttled,

    /// <summary>Any other status that isn't a success.</summary>
    Failed,
}

/// <summary>
/// Raised when a request to a download URL was sent and got a status that isn't a success, other than a <c>401</c> or <c>403</c>. Those throw <see cref="FileUrlExpiredException"/> when the download URL is known to have expired, or <see cref="FileAccessException"/> otherwise.
/// <para>Derives from <see cref="HttpRequestException"/>, and <see cref="HttpRequestException.StatusCode"/> is set. A <c>404</c>, <c>429</c>, or other error status threw <see cref="HttpRequestException"/> before, so an existing <c>catch (HttpRequestException)</c> still catches it. Like those, it isn't a <see cref="FileException"/>.</para>
/// <para>A read through Graph whose status isn't a success, other than a <c>401</c> or <c>403</c>, also throws <see cref="FileDownloadException"/>.</para>
/// <para>Network failures aren't wrapped. They surface as the HTTP client's own exception.</para>
/// </summary>
public class FileDownloadException : HttpRequestException
{
    /// <summary>Lets callers branch without string-matching the message. <c>null</c> when the reason was not specified. See <see cref="FileDownloadReason"/>.</summary>
    public FileDownloadReason? Reason { get; }

    /// <summary>The response's HTTP status. <c>0</c> when it was not specified.</summary>
    public int Status { get; }

    /// <summary>The service's error code, from a JSON error body's <c>error.code</c>, when it had one.</summary>
    public string? ErrorCode { get; }

    /// <summary>The <c>Retry-After</c> header's value, either seconds or an HTTP date, when it was given.</summary>
    public string? RetryAfter { get; }

    /// <summary>
    /// What the service said, truncated, on a Graph read.
    /// Any address on the read URL's host or on the host that answered, and any <c>u!</c> encoded link in it, are replaced by <c>redacted</c>.
    /// Also appended to the message.
    /// </summary>
    public string? Details { get; }

    /// <summary>Initializes a new instance of the <see cref="FileDownloadException"/> class with the reason, the response's status, the service's error code and the <c>Retry-After</c> value.</summary>
    /// <param name="reason">Why the request failed.</param>
    /// <param name="status">The response's HTTP status.</param>
    /// <param name="errorCode">The service's error code, from a JSON error body's <c>error.code</c>.</param>
    /// <param name="retryAfter">The <c>Retry-After</c> header's value.</param>
    public FileDownloadException(
        FileDownloadReason reason,
        int status,
        string? errorCode = null,
        string? retryAfter = null)
        : this(reason, status, errorCode, retryAfter, details: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileDownloadException"/> class with what the service said, appended to the message.</summary>
    internal FileDownloadException(
        FileDownloadReason reason,
        int status,
        string? errorCode,
        string? retryAfter,
        string? details)
        : base(
            string.IsNullOrEmpty(details)
                ? DefaultMessage(reason, status, errorCode, retryAfter)
                : $"{DefaultMessage(reason, status, errorCode, retryAfter)} (service said: {details})",
            null,
            (HttpStatusCode)status)
    {
        Reason = reason;
        Status = status;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
        Details = details;
    }

    /// <summary>A copy of <paramref name="original"/> with <paramref name="suffix"/> added to its message and <paramref name="innerException"/> as its cause.</summary>
    internal FileDownloadException(FileDownloadException original, string suffix, Exception innerException)
        : base(original.Message + suffix, innerException, original.StatusCode)
    {
        Reason = original.Reason;
        Status = original.Status;
        ErrorCode = original.ErrorCode;
        RetryAfter = original.RetryAfter;
        Details = original.Details;
    }

    /// <summary>Initializes a new instance of the <see cref="FileDownloadException"/> class. <see cref="Reason"/> is left <c>null</c>.</summary>
    public FileDownloadException() : base("cannot download file: the request failed")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileDownloadException"/> class with a specified error message. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileDownloadException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileDownloadException"/> class with a specified error message and inner exception. <see cref="Reason"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileDownloadException(string message, Exception innerException) : base(message, innerException)
    {
    }

    // Says what the failure means. Never the URL or the response body: telemetry records a download URL read's message on the download span.
    // A Graph read appends the service's text from Details in the internal constructor.
    // CS8524 is suppressed as in FileException.DescribeActor, so a new reason fails the build here rather than falling into a default arm.
#pragma warning disable CS8524
    private static string DefaultMessage(FileDownloadReason reason, int status, string? errorCode, string? retryAfter)
    {
        string answer = string.IsNullOrEmpty(errorCode) ? $"status {status}" : $"status {status}, code {errorCode}";

        return reason switch
        {
            FileDownloadReason.NotFound => $"cannot download file: the file wasn't found ({answer}). It may have been deleted or moved.",
            FileDownloadReason.Throttled => $"cannot download file: the request was throttled ({answer}). {RetryAfterGuidance(retryAfter)}",
            FileDownloadReason.Failed => $"cannot download file: the request failed ({answer}).",
        };
    }
#pragma warning restore CS8524

    /// <summary>When to retry a throttled download, from its <c>Retry-After</c> value: seconds or an HTTP date.</summary>
    private static string RetryAfterGuidance(string? retryAfter)
    {
        if (string.IsNullOrEmpty(retryAfter))
        {
            return "Retry later.";
        }

        return retryAfter.All(char.IsAsciiDigit) ? $"Retry after {retryAfter} seconds." : $"Retry after {retryAfter}.";
    }
}

/// <summary>
/// Raised when file bytes are requested for a conversation scope whose download path is not implemented.
/// <para>On a bot's turn, <c>personal</c> (1:1) files download from their <c>downloadUrl</c>. On an agentic user's turn, files download through Graph in <c>personal</c>, <c>groupChat</c> and <c>channel</c>. Everything else throws.</para>
/// </summary>
public class FileScopeNotSupportedException : FileException
{
    /// <summary>The conversation scope that is not yet fetchable.</summary>
    public ConversationType? Scope { get; }

    /// <summary>Initializes a new instance of the <see cref="FileScopeNotSupportedException"/> class for the specified scope.</summary>
    /// <param name="scope">The conversation scope that is not yet fetchable.</param>
    public FileScopeNotSupportedException(ConversationType? scope) : base($"downloading files from '{scope?.Value ?? "unknown"}' conversations is not supported via SDK at this time")
    {
        Scope = scope;
    }

    /// <summary>Initializes a new instance of the <see cref="FileScopeNotSupportedException"/> class for the specified scope and error message.</summary>
    /// <param name="scope">The conversation scope that is not yet fetchable.</param>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileScopeNotSupportedException(ConversationType? scope, string message) : base(message)
    {
        Scope = scope;
    }

    /// <summary>Initializes a new instance of the <see cref="FileScopeNotSupportedException"/> class.</summary>
    public FileScopeNotSupportedException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileScopeNotSupportedException"/> class with a specified error message.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileScopeNotSupportedException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileScopeNotSupportedException"/> class with a specified error message and inner exception.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileScopeNotSupportedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when no credential was available for the Graph call. Detectable before any HTTP request.
/// <para>Distinct from <see cref="FileUrlExpiredException"/>, which is terminal: a pre-authorized URL lapsed, and the SDK does not resolve those bytes another way even when a <c>contentUrl</c> and a Graph credential are both present. This exception means the Graph route was ruled out before the request, because no usable credential was available: either a token could not be acquired, or the one acquired carries no file-capable permission.</para>
/// </summary>
public class FileCredentialException : FileException
{
    /// <summary>The identity the fetch was attempted as, when one was selected. <c>null</c> when the failure preceded credential selection.</summary>
    public FileActor? Actor { get; }

    /// <summary>
    /// What went wrong while acquiring the token, when the attempt failed rather than simply returning nothing.
    /// <para>An acquisition that threw and an identity with no permissions both arrive here as "no token", but the fixes differ: one is a transient or configuration fault, the other is a consent problem. Local to this process; contrast <see cref="FileAccessException.Details"/>, which is the service's own words.</para>
    /// </summary>
    public string? Cause { get; }

    /// <summary>Initializes a new instance of the <see cref="FileCredentialException"/> class with the identity a credential was being resolved for and why acquisition failed.</summary>
    /// <param name="actor">The identity a credential was being resolved for, when one had been selected.</param>
    /// <param name="cause">What went wrong while acquiring the token, when the attempt failed.</param>
    public FileCredentialException(FileActor? actor, string? cause = null)
        : base(string.IsNullOrEmpty(cause)
            ? $"cannot fetch file bytes through Graph: {NoCredentialGuidance(actor)}"
            : $"cannot fetch file bytes through Graph: {NoCredentialGuidance(actor)} ({cause})")
    {
        Actor = actor;
        Cause = cause;
    }

    /// <summary>Initializes a new instance of the <see cref="FileCredentialException"/> class with its own message, for a failure the default guidance doesn't fit.</summary>
    internal FileCredentialException(FileActor? actor, string? cause, string message) : base(message)
    {
        Actor = actor;
        Cause = cause;
    }

    /// <summary>Initializes a new instance of the <see cref="FileCredentialException"/> class. <see cref="Actor"/> is left <c>null</c>.</summary>
    public FileCredentialException() : base("cannot fetch file bytes through Graph: no Graph credential was available")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileCredentialException"/> class with a specified error message. <see cref="Actor"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileCredentialException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileCredentialException"/> class with a specified error message and inner exception. <see cref="Actor"/> is left <c>null</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileCredentialException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>Where to go to fix a missing credential, which differs per identity, and says so plainly when no identity had been selected.</summary>
    // CS8524 only covers values outside the declared set, which no caller can produce. Suppressed so that a new
    // declared actor still fails the build as CS8509 instead of being waved through by a default arm. The `null` arm
    // is listed explicitly for the same reason: it is a real case, not a catch-all.
#pragma warning disable CS8524
    internal static string NoCredentialGuidance(FileActor? actor) => actor switch
    {
        // Linked rather than described because the agent permission model is still moving, and stale instructions in an error message are worse than none.
        FileActor.AgenticUser => "the agentic user has no usable Graph permissions. An agent identity gets Graph scopes from its blueprint's inheritable permissions or from a direct grant, and an administrator must consent to them. See https://learn.microsoft.com/entra/agent-id/concept-inheritable-permissions",
        // Graph file reads happen as the agentic user. Granting the app file permissions would make this succeed, which is why the message says it may be used rather than that it cannot.
        FileActor.App => "the app has no usable Graph credential for this file. Graph file retrieval is supported for Agentic Users, which read as their own identity; an app identity and/or user-delegated permissions may be used but are not supported via the SDK at this time",
        // No identity was selected, so neither remedy above applies and naming one would send the reader somewhere wrong.
        null => "no Graph credential was available, and no identity had been selected when the attempt was made",
    };
#pragma warning restore CS8524
}

/// <summary>
/// Raised when the identity used was refused by the storage service.
/// <para>Distinct from <see cref="FileUrlExpiredException"/>, which is terminal: a download URL lapsed, and the SDK does not resolve those bytes another way even when a <c>contentUrl</c> and a Graph credential are both present. This exception means the request was refused by the service after it was made, with a URL that wasn't known to have expired.</para>
/// <para>Graph's <c>401</c> and <c>403</c> throw this, with <see cref="Actor"/> naming the identity Graph was read as. So does SharePoint's <c>401</c> or <c>403</c> on a download URL whose expiry is still in the future, or, when the bot sent its SharePoint token, can't be read, with <see cref="Actor"/> set to <see cref="FileActor.App"/>, because the bot reads download URLs as its own app. When the URL hasn't expired, sending the file again likely won't help. A download URL's other statuses that aren't a success throw <see cref="FileDownloadException"/>.</para>
/// </summary>
public class FileAccessException : FileException
{
    /// <summary>Lets callers branch without string-matching the message. <c>401</c> means the token itself was rejected; <c>403</c> means the identity lacks the grant, and the two have different remedies.</summary>
    public int Status { get; }

    /// <summary>The identity the fetch was attempted as, when one was selected. <c>null</c> when the failure preceded credential selection.</summary>
    public FileActor? Actor { get; }

    /// <summary>
    /// What the storage service itself said, truncated, when it said anything.
    /// On a Graph read, any address on the read URL's host or on the host that answered, and any <c>u!</c> encoded link in it, are replaced by <c>redacted</c>.
    /// <para>A <c>403</c> covers an unconsented scope, a file the identity was never granted, and a drive item that does not exist, which are indistinguishable on the wire: Graph answers all three with <c>403</c>, because telling an unauthorized caller whether a resource exists would disclose it. That collapse is right for branching and wrong for diagnosis, so the original text is kept here rather than discarded.</para>
    /// </summary>
    public string? Details { get; }

    /// <summary>The service's error code, from a JSON error body's <c>error.code</c>, when it was captured.</summary>
    public string? ErrorCode { get; }

    /// <summary>Initializes a new instance of the <see cref="FileAccessException"/> class with the status Graph returned, the identity the fetch was attempted as, and whatever the service said.</summary>
    /// <param name="status">The HTTP status Graph returned.</param>
    /// <param name="actor">The identity the fetch was attempted as.</param>
    /// <param name="details">What the storage service said, already truncated.</param>
    public FileAccessException(int status, FileActor? actor = null, string? details = null)
        : base(string.IsNullOrEmpty(details)
            ? $"cannot fetch file bytes through Graph: {AccessGuidance(status, actor)}"
            : $"cannot fetch file bytes through Graph: {AccessGuidance(status, actor)} (service said: {details})")
    {
        Status = status;
        Actor = actor;
        Details = details;
    }

    /// <summary>A copy of <paramref name="original"/> with <paramref name="suffix"/> added to its message and <paramref name="innerException"/> as its cause.</summary>
    internal FileAccessException(FileAccessException original, string suffix, Exception innerException)
        : base(original.Message + suffix, innerException)
    {
        Status = original.Status;
        Actor = original.Actor;
        Details = original.Details;
        ErrorCode = original.ErrorCode;
    }

    /// <summary>Initializes a new instance of the <see cref="FileAccessException"/> class. <see cref="Status"/> is left <c>0</c>.</summary>
    public FileAccessException() : base("cannot fetch file bytes through Graph: access was denied")
    {
    }

    /// <summary>A refusal with its own message, carrying the service's error code and text, when it gave them, as <see cref="ErrorCode"/> and <see cref="Details"/>.</summary>
    private FileAccessException(string message, int status, FileActor actor, string? errorCode, string? details = null) : base(message)
    {
        Status = status;
        Actor = actor;
        ErrorCode = errorCode;
        Details = details;
    }

    /// <summary>
    /// SharePoint answered <c>401</c> or <c>403</c> for a download URL whose expiry is still in the future, or, when the bot's token was sent, can't be read. The bot reads download URLs as its own app, so the identity refused is <see cref="FileActor.App"/>.
    /// <para>The message never names the URL: telemetry records it on the download span.</para>
    /// </summary>
    /// <param name="status">The HTTP status SharePoint returned.</param>
    /// <param name="errorCode">SharePoint's error code, when its body gave one.</param>
    /// <param name="expiryKnown"><c>true</c> when the URL's expiry was read and is still in the future, <c>false</c> when it can't be read.</param>
    internal static FileAccessException DownloadUrlRefused(int status, string? errorCode, bool expiryKnown)
    {
        string answer = string.IsNullOrEmpty(errorCode) ? $"status {status}" : $"status {status}, code {errorCode}";
        string guidance = expiryKnown
            ? "The download URL hasn't expired, so sending the file again likely won't help."
            : "The download URL's expiry couldn't be read, so it isn't known to have expired. If the file wasn't sent recently, it may have to be sent again.";

        return new FileAccessException(
            $"cannot download file: SharePoint refused the request for {DescribeActor(FileActor.App)} ({answer}). {guidance}",
            status,
            FileActor.App,
            errorCode);
    }

    /// <summary>Initializes a new instance of the <see cref="FileAccessException"/> class for a Graph read's refusal, with the service's error code.</summary>
    /// <param name="status">The HTTP status Graph returned.</param>
    /// <param name="actor">The identity the fetch was attempted as.</param>
    /// <param name="details">What the storage service said, already truncated.</param>
    /// <param name="errorCode">The service's error code, from a JSON error body's <c>error.code</c>.</param>
    internal FileAccessException(int status, FileActor? actor, string? details, string? errorCode)
        : this(status, actor, details)
    {
        ErrorCode = errorCode;
    }

    /// <summary>
    /// Graph redirected the read and the host it redirected to answered <c>401</c>.
    /// <para>The message never names the URL.</para>
    /// </summary>
    /// <param name="details">What the storage service said, already truncated.</param>
    /// <param name="errorCode">The service's error code, from a JSON error body's <c>error.code</c>.</param>
    internal static FileAccessException RedirectRefused(string? details, string? errorCode)
    {
        string message = "cannot fetch file bytes through Graph: the redirect to SharePoint was refused for the agentic user. The tenant may have turned off pre-authenticated download URLs";
        return new FileAccessException(string.IsNullOrEmpty(details) ? message : $"{message} (service said: {details})", 401, FileActor.AgenticUser, errorCode, details);
    }

    /// <summary>Initializes a new instance of the <see cref="FileAccessException"/> class with a specified error message. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public FileAccessException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileAccessException"/> class with a specified error message and inner exception. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public FileAccessException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>Say what a refusal means, which depends on the status: a rejected token and an insufficient grant have different remedies.</summary>
    private static string AccessGuidance(int status, FileActor? actor)
    {
        string asWho = DescribeActor(actor);

        return status switch
        {
            401 => $"the token presented for {asWho} was rejected. It may have expired, or been issued for the wrong audience or tenant",
            403 => $"access was denied for {asWho}. The required scope may not be consented, the file may never have been shared with that identity, or the drive item may not exist",
            _ => $"the request for {asWho} was refused with status {status}",
        };
    }
}

/// <summary>
/// Raised when the Teams service could not convert an inline image for download, answering <c>415</c>.
/// <para>The same image sent as a file attachment downloads normally.</para>
/// </summary>
public class InlineImageTransformationException : FileException
{
    /// <summary>The HTTP status, <c>415</c>.</summary>
    public int Status { get; }

    /// <summary>The service's error code, such as <c>TransformationFailed</c>, when the response carried one.</summary>
    public string? Code { get; }

    /// <summary>The service's message, verbatim and truncated, when present.</summary>
    public string? Details { get; }

    /// <summary>The identity the fetch was attempted as.</summary>
    public FileActor? Actor { get; }

    /// <summary>Initializes a new instance of the <see cref="InlineImageTransformationException"/> class with the status the Teams service returned, the identity the fetch was attempted as, its message, and its error code.</summary>
    /// <param name="status">The HTTP status the Teams service returned.</param>
    /// <param name="actor">The identity the fetch was attempted as.</param>
    /// <param name="details">What the service said, already truncated.</param>
    /// <param name="code">The service's error code, when the response carried one.</param>
    public InlineImageTransformationException(int status, FileActor? actor = null, string? details = null, string? code = null)
        : base(WithDetails($"cannot download inline image: the Teams service could not convert it for download ({(string.IsNullOrEmpty(code) ? $"status {status}" : $"status {status}, code {code}")}). Some image formats, such as BMP and AVIF, cannot be converted by the Teams service, so Teams shows a placeholder, and they cannot be downloaded. Ask the user to send the image as a file attachment instead", details))
    {
        Status = status;
        Code = code;
        Details = details;
        Actor = actor;
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageTransformationException"/> class. <see cref="Status"/> is left <c>0</c>.</summary>
    public InlineImageTransformationException() : base("cannot download inline image: the Teams service could not convert it for download")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageTransformationException"/> class with a specified error message. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public InlineImageTransformationException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageTransformationException"/> class with a specified error message and inner exception. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public InlineImageTransformationException(string message, Exception innerException) : base(message, innerException)
    {
    }

    private static string WithDetails(string message, string? details)
        => string.IsNullOrEmpty(details) ? message : $"{message} (service said: {details})";
}

/// <summary>
/// Raised when the Bot API refused the token presented for an inline image, answering <c>401</c> or <c>403</c>.
/// <para>Inline images are read with the same Bot API token the app uses to reply in that conversation (an agentic user token for agentic identities), not Graph, so this is distinct from <see cref="FileAccessException"/>.</para>
/// </summary>
public class InlineImageAccessException : FileException
{
    /// <summary><c>401</c> means the token itself was rejected; <c>403</c> means the identity is not allowed to read the image.</summary>
    public int Status { get; }

    /// <summary>The identity the fetch was attempted as.</summary>
    public FileActor? Actor { get; }

    /// <summary>The service's message, verbatim and truncated, when present.</summary>
    public string? Details { get; }

    /// <summary>Initializes a new instance of the <see cref="InlineImageAccessException"/> class with the status the Bot API returned, the identity the fetch was attempted as, and whatever the service said.</summary>
    /// <param name="status">The HTTP status the Bot API returned.</param>
    /// <param name="actor">The identity the fetch was attempted as.</param>
    /// <param name="details">What the service said, already truncated.</param>
    public InlineImageAccessException(int status, FileActor? actor = null, string? details = null)
        : base(string.IsNullOrEmpty(details)
            ? $"cannot download inline image: {AccessGuidance(status, actor)}"
            : $"cannot download inline image: {AccessGuidance(status, actor)} (service said: {details})")
    {
        Status = status;
        Actor = actor;
        Details = details;
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageAccessException"/> class. <see cref="Status"/> is left <c>0</c>.</summary>
    public InlineImageAccessException() : base("cannot download inline image: the Bot API token was rejected")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageAccessException"/> class with a specified error message. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    public InlineImageAccessException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="InlineImageAccessException"/> class with a specified error message and inner exception. <see cref="Status"/> is left <c>0</c>.</summary>
    /// <param name="message">The error message that describes the reason for the exception.</param>
    /// <param name="innerException">The underlying exception that caused this exception.</param>
    public InlineImageAccessException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>Say what a refusal means, which depends on the status: a rejected token and a denied identity have different remedies.</summary>
    private static string AccessGuidance(int status, FileActor? actor)
    {
        string asWho = DescribeActor(actor);

        return status switch
        {
            401 => $"the Bot API token presented for {asWho} was rejected (status 401). It may have expired, or been issued for the wrong audience or tenant",
            403 => $"access was denied for {asWho} (status 403). The identity is not allowed to read the image",
            _ => $"the Bot API token presented for {asWho} was rejected with status {status}",
        };
    }
}
