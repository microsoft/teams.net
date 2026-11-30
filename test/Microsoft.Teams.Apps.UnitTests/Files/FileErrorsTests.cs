// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Apps.Schema;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// The shape of the file exception hierarchy, which callers branch on.
/// </summary>
public class FileErrorsTests
{
    [Fact]
    public void EveryFileFailure_IsCatchableAsOneType()
    {
        // Re-parenting under FileException widens the hierarchy rather than narrowing it: existing catch clauses
        // still hold, and one clause now covers a failure mode added later.
        Assert.IsAssignableFrom<FileException>(new FileUrlExpiredException(FileUrlExpiredReason.FirstFetch));
        Assert.IsAssignableFrom<FileException>(new FileSharePointTokenException(FileSharePointTokenReason.NoCredential));
        Assert.IsAssignableFrom<FileException>(new FileScopeNotSupportedException(ConversationType.GroupChat));
        Assert.IsAssignableFrom<FileException>(new FileCredentialException(FileActor.App));
        Assert.IsAssignableFrom<FileException>(new FileAccessException(403, FileActor.AgenticUser));
        Assert.IsAssignableFrom<FileException>(new InlineImageTransformationException(415));
        Assert.IsAssignableFrom<FileException>(new InlineImageAccessException(401, FileActor.App));
    }

    [Fact]
    public void ExistingCatchClausesStillMatch()
    {
        Assert.IsAssignableFrom<Exception>(new FileUrlExpiredException(FileUrlExpiredReason.Reread));
        Assert.IsType<FileUrlExpiredException>(new FileUrlExpiredException(FileUrlExpiredReason.Reread));
        Assert.IsType<FileScopeNotSupportedException>(new FileScopeNotSupportedException(ConversationType.Channel));
    }

    [Fact]
    public void CredentialError_NamesNoIdentity_WhenNoneWasSelected()
    {
        // This previously defaulted to the app's wording. That reads as guidance: the app message tells the reader an
        // app identity "may be used but is not supported", which is the wrong remedy for a failure where no identity
        // was ever chosen. Naming nobody is the honest answer.
        FileCredentialException error = new(actor: null);

        Assert.Null(error.Actor);
        Assert.Contains("no identity had been selected", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("the app has no usable Graph credential", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FileActor.App, "the app")]
    [InlineData(FileActor.AgenticUser, "the agentic user")]
    public void EveryActorIsNamedInProse(FileActor actor, string expected)
    {
        // Both members of the enum are covered, which is the point: `Actor` sits in return position on
        // `FileAccessException`, so a member added later without prose here would produce an error message that
        // names no identity at all. The rows must track the enum.
        FileAccessException error = new(403, actor);

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AccessError_KeepsA401DistinguishableFromA403()
    {
        // The two have different remedies: a 401 says the token was rejected, a 403 says the identity lacks the
        // grant. Collapsing them sends a reader to inspect file sharing when the real fault is the token.
        FileAccessException unauthorized = new(401, FileActor.AgenticUser);
        FileAccessException forbidden = new(403, FileActor.AgenticUser);

        Assert.Equal(401, unauthorized.Status);
        Assert.Contains("rejected", unauthorized.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("never have been shared", unauthorized.Message, StringComparison.Ordinal);
        Assert.Contains("never have been shared", forbidden.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AccessError_OmitsTheServiceSuffix_WhenTheServiceSaidNothing()
    {
        FileAccessException error = new(403, FileActor.AgenticUser);

        Assert.Null(error.Details);
        Assert.DoesNotContain("service said", error.Message, StringComparison.Ordinal);
        Assert.Contains("the agentic user", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpiredUrl_FirstFetch_StatesTheUrlCannotBeRenewed_AndOffersNoRemedy()
    {
        FileUrlExpiredException error = new(FileUrlExpiredReason.FirstFetch);

        Assert.DoesNotContain("not available via the SDK", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Files.Read.All", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Graph", error.Message, StringComparison.Ordinal);
        Assert.Contains("sent again", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpiredUrl_Reread_StillPointsAtReusingTheDownloadedFile()
    {
        FileUrlExpiredException error = new(FileUrlExpiredReason.Reread);

        Assert.Contains("DownloadedFile", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Files.Read.All", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FileSharePointTokenReason.NoCredential, "SharePoint doesn't support tokens issued for a client secret for file downloads. Configure a certificate, a federated identity credential or a managed identity for the bot.")]
    [InlineData(FileSharePointTokenReason.CredentialFailed, "The error's `InnerException` has the reason. Common causes: the bot's app has no service principal in the file's tenant, or its certificate, federated identity credential or managed identity is missing, expired or doesn't match.")]
    [InlineData(FileSharePointTokenReason.NoTenant, "neither the file attachment nor the conversation has a tenant ID")]
    [InlineData(FileSharePointTokenReason.ClientSecretToken, "the SharePoint token came from a client secret, which SharePoint doesn't support for file downloads")]
    [InlineData(FileSharePointTokenReason.AgenticIdentity, "this turn is from an agentic identity, which never sends the bot's SharePoint token")]
    public void SharePointTokenError_SaysWhyThereWasNoToken_AndThatNothingWasSent(FileSharePointTokenReason reason, string why)
    {
        InvalidOperationException cause = new("not-a-real-failure");
        FileSharePointTokenException error = new(reason);
        FileSharePointTokenException withCause = new(reason, cause);

        Assert.Equal(reason, error.Reason);
        Assert.StartsWith("cannot download file: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
        Assert.Contains("only pre-authorized download URLs are fetched without", error.Message, StringComparison.Ordinal);
        Assert.Contains("no request was sent", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(reason, withCause.Reason);
        Assert.Equal(error.Message, withCause.Message);
        Assert.Same(cause, withCause.InnerException);
    }

    [Fact]
    public void SharePointTokenError_LeavesTheReasonUnset_WhenBuiltWithoutOne()
    {
        InvalidOperationException cause = new("not-a-real-failure");
        FileSharePointTokenException[] errors = [new(), new("not-a-real-message"), new("not-a-real-message", cause)];

        Assert.All(errors, error => Assert.Null(error.Reason));
        Assert.Equal("cannot download file: there's no SharePoint token, and only pre-authorized download URLs are fetched without one, so no request was sent", errors[0].Message);
        Assert.Equal("not-a-real-message", errors[1].Message);
        Assert.Same(cause, errors[2].InnerException);
    }

    /// <summary>
    /// The release threw <see cref="HttpRequestException"/> for these statuses, so an existing <c>catch (HttpRequestException)</c> still catches it, with the status.
    /// It isn't a <see cref="FileException"/>.
    /// </summary>
    [Fact]
    public void DownloadError_IsCaughtWhereTheReleasesHttpRequestExceptionWas_ButNotAsAFileException()
    {
        HttpRequestException error = Assert.IsAssignableFrom<HttpRequestException>(new FileDownloadException(FileDownloadReason.Failed, 500));

        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        Assert.False(typeof(FileException).IsAssignableFrom(typeof(FileDownloadException)));
    }

    [Theory]
    [InlineData(FileDownloadReason.NotFound, 404, "itemNotFound", "30", "cannot download file: the file wasn't found (status 404, code itemNotFound). It may have been deleted or moved.")]
    [InlineData(FileDownloadReason.Throttled, 429, null, null, "cannot download file: the request was throttled (status 429). Retry later.")]
    [InlineData(FileDownloadReason.Throttled, 503, null, "30", "cannot download file: the request was throttled (status 503). Retry after 30 seconds.")]
    [InlineData(FileDownloadReason.Throttled, 429, "activityLimitReached", "Wed, 11 Nov 2026 12:00:00 GMT", "cannot download file: the request was throttled (status 429, code activityLimitReached). Retry after Wed, 11 Nov 2026 12:00:00 GMT.")]
    [InlineData(FileDownloadReason.Failed, 500, null, null, "cannot download file: the request failed (status 500).")]
    [InlineData(FileDownloadReason.Failed, 502, "", "30", "cannot download file: the request failed (status 502).")]
    public void DownloadError_SaysWhatTheFailureMeans_WithTheStatusAndCode(FileDownloadReason reason, int status, string? errorCode, string? retryAfter, string expected)
    {
        FileDownloadException error = new(reason, status, errorCode, retryAfter);

        Assert.Equal(expected, error.Message);
        Assert.Equal(reason, error.Reason);
        Assert.Equal(status, error.Status);
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(errorCode, error.ErrorCode);
        Assert.Equal(retryAfter, error.RetryAfter);
    }

    [Fact]
    public void DownloadError_LeavesTheReasonAndStatusUnset_WhenBuiltWithoutThem()
    {
        InvalidOperationException cause = new("not-a-real-failure");
        FileDownloadException[] errors = [new(), new("not-a-real-message"), new("not-a-real-message", cause)];

        Assert.All(errors, error =>
        {
            Assert.Null(error.Reason);
            Assert.Equal(0, error.Status);
            Assert.Null(error.StatusCode);
        });
        Assert.Equal("cannot download file: the request failed", errors[0].Message);
        Assert.Equal("not-a-real-message", errors[1].Message);
        Assert.Same(cause, errors[2].InnerException);
    }
}
