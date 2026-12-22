// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;

namespace Microsoft.Teams.Apps.Diagnostics;

/// <summary>
/// Singletons for the Apps-level <see cref="ActivitySource"/>, <see cref="Meter"/>, and instruments.
/// Internal to <c>Microsoft.Teams.Apps</c>.
/// </summary>
internal static class AppsTelemetry
{
    private const string s_version = ThisAssembly.NuGetPackageVersion;

    public static readonly ActivitySource Source =
        new(TeamsBotApplicationTelemetry.ActivitySourceName, s_version);

    public static readonly Meter Meter =
        new(TeamsBotApplicationTelemetry.MeterName, s_version);

    public static readonly Counter<long> HandlerDispatched =
        Meter.CreateCounter<long>(Metrics.HandlerDispatched, description: "Total handler invocations dispatched by the router.");

    public static readonly Histogram<double> HandlerDuration =
        Meter.CreateHistogram<double>(Metrics.HandlerDuration, unit: "ms", description: "Duration of individual handler invocations.");

    public static readonly Counter<long> HandlerFailures =
        Meter.CreateCounter<long>(Metrics.HandlerFailures, description: "Total handler invocations that threw an exception.");

    public static readonly Counter<long> HandlerUnmatched =
        Meter.CreateCounter<long>(Metrics.HandlerUnmatched, description: "Total activities that found no matching route.");

    // ── State instruments ────────────────────────────────────────────────

    public static readonly Histogram<double> StateLoadDuration =
        Meter.CreateHistogram<double>(Metrics.StateLoadDuration, unit: "ms", description: "Duration of state load from cache.");

    public static readonly Histogram<double> StateSaveDuration =
        Meter.CreateHistogram<double>(Metrics.StateSaveDuration, unit: "ms", description: "Duration of state save to cache.");

    public static readonly Counter<long> StateCacheErrors =
        Meter.CreateCounter<long>(Metrics.StateCacheErrors, description: "Total cache operation failures for turn state.");

    public static readonly Histogram<long> StateBytesRead =
        Meter.CreateHistogram<long>(Metrics.StateBytesRead, unit: "By", description: "Bytes read from cache per state load.");

    public static readonly Histogram<long> StateBytesWritten =
        Meter.CreateHistogram<long>(Metrics.StateBytesWritten, unit: "By", description: "Bytes written to cache per state save.");

    // ── OAuth instruments ────────────────────────────────────────────────

    public static readonly Counter<long> OAuthOperationCount =
        Meter.CreateCounter<long>(Metrics.OAuthOperations, description: "Total OAuth flow operations attempted. For verify_state and signin_failure invokes, each per-flow attempt is counted independently in multi-connection deployments.");

    public static readonly Histogram<double> OAuthOperationDuration =
        Meter.CreateHistogram<double>(Metrics.OAuthOperationDuration, unit: "ms", description: "Duration of OAuth flow operations.");

    public static readonly Counter<long> OAuthErrors =
        Meter.CreateCounter<long>(Metrics.OAuthErrors, description: "Total OAuth flow operations that failed with an unexpected exception. Expected protocol fallbacks (HTTP 404/400/412 from the Token Service) are not counted here; they are recorded as oauth.result=failure on teams.oauth.operations instead.");

    // ── File instruments ─────────────────────────────────────────────────

    public static readonly Counter<long> FilesDownloadRequests =
        Meter.CreateCounter<long>(Metrics.FilesDownloadRequests, description: "Total requests the file helpers sent to a personal file's download URL or, on an agentic user's turn, to Graph, plus downloads stopped because there was no SharePoint token for a URL that isn't pre-authorized.");

    /// <summary>
    /// Span names used in the <see cref="AppsTelemetry"/> source.
    /// </summary>
    public static class Spans
    {
        public const string Handler = "handler";
        public const string State = "state";
        public const string OAuth = "oauth";
        public const string Client = "client";
        public const string AuthOutbound = "auth.outbound";
        public const string FilesDownload = "files.download";
    }

    /// <summary>
    /// Custom tag names used in the <see cref="AppsTelemetry"/> source and instruments.
    /// </summary>
    public static class Tags
    {
        public const string HandlerType = "handler.type";
        public const string ActivityType = "activity.type";
        public const string InvokeName = "invoke.name";
        public const string Client = "client.name";
        public const string ServiceUrl = "service.url";

        // Client tags
        public const string ClientOperation = "client.operation";

        // State tags
        public const string StateConversationHit = "state.conversation.hit";
        public const string StateUserHit = "state.user.hit";
        public const string StateConversationDirty = "state.conversation.dirty";
        public const string StateUserDirty = "state.user.dirty";
        public const string StateBytesRead = "state.bytes.read";
        public const string StateBytesWritten = "state.bytes.written";
        public const string StateOperation = "state.operation";

        // OAuth tags
        public const string OAuthConnection = "oauth.connection";
        public const string OAuthOperation = "oauth.operation";
        public const string OAuthResult = "oauth.result";
        public const string OAuthErrorType = "oauth.error.type";
        public const string OAuthFailureCode = "oauth.failure.code";
        public const string OAuthCallbackInvoked = "oauth.callback.invoked";
        public const string InvokeResponseStatus = "invoke.response.status";

        // Auth tags
        public const string AuthFlow = "auth.flow";
        public const string AuthScope = "auth.scope";
        public const string AuthCredentialUse = "auth.credential.use";
        public const string AuthCredentialKind = "auth.credential.kind";
        public const string AuthTenantSource = "auth.tenant.source";
        public const string AuthTokenResult = "auth.token.result";
        public const string AuthErrorCode = "auth.error.code";

        // File download tags. Never the URL, which can carry a credential of its own.
        public const string FilesDownloadToken = "files.download.token";
        public const string FilesDownloadNoTokenReason = "files.download.no_token_reason";
        public const string FilesDownloadUrlPreAuthorized = "files.download.url.pre_authorized";
        public const string FilesDownloadUrlExpired = "files.download.url.expired";
        public const string FilesDownloadStopped = "files.download.stopped";
        public const string FilesDownloadErrorReason = "files.download.error_reason";
        /// <summary>
        /// On an agentic user's turn, on the span, which read produced the result; on the counter, which read the request was: see <see cref="FilesDownloadRoutes"/>.
        /// Not set on other reads.
        /// </summary>
        public const string FilesDownloadRoute = "files.download.route";
        /// <summary>
        /// The link read's status, when a failed link read fell back to the file's <c>contentUrl</c>.
        /// On the span only.
        /// </summary>
        public const string FilesDownloadLinkStatus = "files.download.link_status";
        // On the span only, never the counter, whose tags have to stay low-cardinality.
        public const string FilesDownloadErrorCode = "files.download.error_code";
        public const string HttpResponseStatusCode = "http.response.status_code";
    }

    public static class Metrics
    {
        public const string HandlerDispatched = "teams.handler.dispatched";
        public const string HandlerDuration = "teams.handler.duration";
        public const string HandlerFailures = "teams.handler.failures";
        public const string HandlerUnmatched = "teams.handler.unmatched";
        // State metrics
        public const string StateLoadDuration = "teams.state.load.duration";
        public const string StateSaveDuration = "teams.state.save.duration";
        public const string StateCacheErrors = "teams.state.cache.errors";
        public const string StateBytesRead = "teams.state.bytes.read";
        public const string StateBytesWritten = "teams.state.bytes.written";

        // OAuth metrics
        public const string OAuthOperations = "teams.oauth.operations";
        public const string OAuthOperationDuration = "teams.oauth.operation.duration";
        public const string OAuthErrors = "teams.oauth.errors";

        // File metrics
        public const string FilesDownloadRequests = "teams.files.download.requests";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.ClientOperation"/> tag.
    /// </summary>
    public static class ClientOperations
    {
        public const string GetTeamById = "getTeamById";
        public const string GetTeamConversations = "getTeamConversations";
        public const string GetMeetingById = "getMeetingById";
        public const string GetMeetingParticipant = "getMeetingParticipant";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.Client"/> tag.
    /// </summary>
    public static class Clients
    {
        public const string Team = "team";
        public const string Meeting = "meeting";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.AuthFlow"/> tag.
    /// </summary>
    public static class AuthFlows
    {
        public const string AppOnly = "app_only";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.AuthCredentialUse"/> tag.
    /// </summary>
    public static class AuthCredentialUses
    {
        /// <summary>The credential the file helpers use for the SharePoint token.</summary>
        public const string SharePoint = "sharepoint";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.AuthTenantSource"/> tag: where the tenant the SharePoint token was requested in came from.
    /// </summary>
    public static class AuthTenantSources
    {
        public const string Attachment = "attachment";
        public const string Conversation = "conversation";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.AuthTokenResult"/> tag.
    /// </summary>
    public static class AuthTokenResults
    {
        /// <summary>A token was returned.</summary>
        public const string Acquired = "acquired";
        /// <summary>The request completed without a token.</summary>
        public const string None = "none";
        /// <summary>The request threw.</summary>
        public const string Failed = "failed";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.FilesDownloadToken"/> tag.
    /// </summary>
    public static class FilesDownloadTokens
    {
        public const string Sent = "sent";
        public const string NotSent = "not_sent";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.FilesDownloadNoTokenReason"/> tag: why a file download had no SharePoint token.
    /// </summary>
    public static class FilesDownloadNoTokenReasons
    {
        /// <summary>The bot has no credential for file downloads, or an obsolete overload that sends no token was used.</summary>
        public const string NoCredential = "no_credential";
        /// <summary>The credential returned no token or threw.</summary>
        public const string CredentialFailed = "credential_failed";
        /// <summary>The only token the credential gave was issued for a client secret, which SharePoint doesn't support for file downloads, so it wasn't sent.</summary>
        public const string ClientSecretToken = "client_secret_token";
        /// <summary>The activity isn't one Teams sends: it isn't from Teams, the download URL isn't on SharePoint or OneDrive, there's no tenant ID, or an agentic recipient has no agentic app ID.</summary>
        public const string UnexpectedActivity = "unexpected_activity";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.FilesDownloadErrorReason"/> tag: why a sent file download request failed.
    /// </summary>
    public static class FilesDownloadErrorReasons
    {
        /// <summary>The download URL expired.</summary>
        public const string Expired = "expired";
        /// <summary>SharePoint refused a download URL that hasn't expired.</summary>
        public const string Refused = "refused";
        /// <summary><c>404</c>.</summary>
        public const string NotFound = "not_found";
        /// <summary><c>429</c>, or <c>503</c> with <c>Retry-After</c>.</summary>
        public const string Throttled = "throttled";
        /// <summary>Any other status that isn't a success.</summary>
        public const string Failed = "failed";
        /// <summary>The caller cancelled the download before a response arrived.</summary>
        public const string Cancelled = "cancelled";
        /// <summary>The request failed before a response arrived, such as a connection failure or a timeout.</summary>
        public const string Network = "network";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.FilesDownloadRoute"/> tag: which read produced an agentic user's file, its sharing link, its <c>contentUrl</c>, or its <c>contentUrl</c> after a failed link read.
    /// </summary>
    public static class FilesDownloadRoutes
    {
        public const string Link = "link";
        public const string ContentUrl = "content_url";
        public const string Fallback = "fallback";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.FilesDownloadUrlExpired"/> tag: a refused download URL's expiry. A string, because <see cref="Unknown"/> isn't a boolean.
    /// </summary>
    public static class FilesDownloadUrlExpiry
    {
        /// <summary>The URL's expiry has passed: it is now or earlier, by the bot's clock.</summary>
        public const string Expired = "true";
        /// <summary>The URL's expiry is still in the future, by the bot's clock.</summary>
        public const string Fresh = "false";
        /// <summary>The URL's expiry can't be read.</summary>
        public const string Unknown = "unknown";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.StateOperation"/> tag.
    /// </summary>
    public static class StateOperations
    {
        public const string Load = "load";
        public const string Save = "save";
        public const string Delete = "delete";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.OAuthOperation"/> tag.
    /// Low cardinality: one of seven well-known operation names.
    /// </summary>
    public static class OAuthOperations
    {
        public const string SignIn = "signin";
        public const string SignOut = "signout";
        public const string GetToken = "get_token";
        public const string TokenExchange = "token_exchange";
        public const string VerifyState = "verify_state";
        public const string SignInFailure = "signin_failure";
        public const string ConnectionStatus = "connection_status";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.OAuthResult"/> tag.
    /// </summary>
    public static class OAuthResults
    {
        /// <summary>SignIn returned a cached token without sending an OAuthCard.</summary>
        public const string Cached = "token_cached";
        /// <summary>SignIn sent an OAuthCard because no cached token was found.</summary>
        public const string CardSent = "signin_card_sent";
        /// <summary>GetToken found a cached token in the Token Store.</summary>
        public const string Hit = "token_found";
        /// <summary>GetToken found no cached token in the Token Store.</summary>
        public const string Miss = "token_not_found";
        /// <summary>Operation completed successfully.</summary>
        public const string Success = "operation_succeeded";
        /// <summary>Expected protocol failure (e.g., Token Service returned 404/400/412, or null state).</summary>
        public const string Failure = "operation_failed";
        /// <summary>Duplicate signin/tokenExchange invoke; deduplicated to a 200 no-op.</summary>
        public const string Duplicate = "request_deduplicated";
        /// <summary>verify_state attempted on a flow whose connection didn't match the code.</summary>
        public const string NoToken = "connection_not_matched";
        /// <summary>signin_failure invoke acknowledged and forwarded to the OnSignInFailure callback.</summary>
        public const string Notified = "failure_callback_notified";
    }

    /// <summary>
    /// Values used for the <see cref="Tags.OAuthErrorType"/> tag.
    /// Set only on the <see cref="OAuthErrors"/> counter and on spans when an unexpected exception escapes.
    /// </summary>
    public static class OAuthErrorTypes
    {
        public const string HttpError = "http_error";
        public const string InvalidOperation = "invalid_op";
        public const string EmptyToken = "empty_token";
    }

    /// <summary>
    /// Special <see cref="Tags.OAuthConnection"/> value used by operations that span all connections
    /// (e.g., <c>connection_status</c> returns the status of every registered OAuth connection).
    /// </summary>
    public const string OAuthAllConnections = "all";

    private static readonly Regex s_entraErrorCode = new(@"\bAADSTS\d+\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// The first Entra error code, such as <c>AADSTS700016</c>, in an exception's message or the messages of its inner exceptions, for the
    /// <see cref="Tags.AuthErrorCode"/> tag. <c>null</c> when there's none.
    /// </summary>
    internal static string? EntraErrorCodeOf(Exception? exception)
    {
        for (int depth = 0; exception is not null && depth < 5; depth++, exception = exception.InnerException)
        {
            try
            {
                Match match = s_entraErrorCode.Match(exception.Message);

                if (match.Success)
                {
                    return match.Value;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }

        return null;
    }
}
