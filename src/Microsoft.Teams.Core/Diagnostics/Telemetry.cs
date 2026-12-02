// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Microsoft.Teams.Core.Diagnostics;

/// <summary>
/// Singletons for the SDK's <see cref="ActivitySource"/>, <see cref="Meter"/>, and instruments.
/// Internal to <c>Microsoft.Teams.Core</c>.
/// </summary>
internal static class Telemetry
{
    private const string s_version = ThisAssembly.NuGetPackageVersion;

    public static readonly ActivitySource Source =
        new(CoreTelemetryNames.ActivitySourceName, s_version);

    public static readonly Meter Meter =
        new(CoreTelemetryNames.MeterName, s_version);

    public static readonly Counter<long> ActivitiesReceived =
        Meter.CreateCounter<long>("teams.activities.received", description: "Total activities received by the bot.");

    public static readonly Histogram<double> TurnDuration =
        Meter.CreateHistogram<double>("teams.turn.duration", unit: "ms", description: "Duration of full turn processing.");

    public static readonly Counter<long> HandlerErrors =
        Meter.CreateCounter<long>("teams.handler.errors", description: "Total exceptions thrown during turn processing.");

    public static readonly Histogram<double> MiddlewareDuration =
        Meter.CreateHistogram<double>("teams.middleware.duration", unit: "ms", description: "Duration of individual middleware execution.");

    public static readonly Counter<long> OutboundCalls =
        Meter.CreateCounter<long>("teams.outbound.calls", description: "Total outbound Core HTTP client calls.");

    public static readonly Counter<long> OutboundErrors =
        Meter.CreateCounter<long>("teams.outbound.errors", description: "Total outbound Core HTTP client call errors.");

    public static readonly Histogram<double> OutboundDuration =
        Meter.CreateHistogram<double>("teams.outbound.duration", unit: "ms", description: "Duration of Core HTTP client calls.");

    public static readonly Counter<long> AppTokenClientSecretSharePoint =
        Meter.CreateCounter<long>("teams.auth.app_token.client_secret_sharepoint", description: "Tokens issued for a client secret that GetAppTokenAsync returned for a SharePoint scope. SharePoint doesn't support tokens issued for a client secret for file downloads.");

    // Each bot's section records its own points. Bots configured the same way share a point, as OpenTelemetry merges points with the same tags.
    private static readonly ConcurrentDictionary<string, Measurement<int>[]> s_configuredCredentials = new(StringComparer.Ordinal);

    public static readonly ObservableGauge<int> ConfiguredCredentials =
        Meter.CreateObservableGauge("teams.auth.credentials", ConfiguredCredentialPoints, description: "The kinds of credential the app's bots have configured for their own tokens and for file downloads, one point for each distinct set of tags. Always 1.");

    /// <summary>Record the kinds of credential a bot's section has configured, which <see cref="ConfiguredCredentials"/> then reports.</summary>
    public static void RecordConfiguredCredentials(string sectionName, Measurement<int>[] points) => s_configuredCredentials[sectionName] = points;

    /// <summary>Forget what every section recorded. For tests.</summary>
    internal static void ClearConfiguredCredentials() => s_configuredCredentials.Clear();

    private static IEnumerable<Measurement<int>> ConfiguredCredentialPoints()
        => s_configuredCredentials.Values.SelectMany(points => points).DistinctBy(point => string.Join(';', point.Tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").Order(StringComparer.Ordinal)));

    /// <summary>
    /// Span names for telemetry emitted by the SDK. These are used to identify spans in traces.
    /// </summary>
    public static class Spans
    {
        public const string Turn = "turn";
        public const string Middleware = "middleware";
        public const string AuthOutbound = "auth.outbound";
        public const string Client = "client";
    }

    /// <summary>
    /// Custom tag names for telemetry emitted by the SDK. These are used to add additional context to spans and metrics.
    /// </summary>
    public static class Tags
    {
        public const string ActivityType = "activity.type";
        public const string ActivityId = "activity.id";
        public const string ConversationId = "conversation.id";
        public const string ChannelId = "channel.id";
        public const string BotId = "bot.id";
        public const string ServiceUrl = "service.url";
        public const string MiddlewareName = "middleware.name";
        public const string MiddlewareIndex = "middleware.index";
        public const string AuthFlow = "auth.flow";
        public const string AuthScope = "auth.scope";
        public const string AuthCredentialUse = "auth.credential.use";
        public const string AuthCredentialKind = "auth.credential.kind";
        public const string AuthCertificateSource = "auth.certificate.source";
        public const string AuthTokenCachedSecretDropped = "auth.token.cached_secret_dropped";
        public const string Client = "client.name";
        public const string ClientOperation = "client.operation";
    }

    /// <summary>
    /// Values for the <c>auth.credential.use</c> tag: which of the bot's credentials a point or a span is about.
    /// </summary>
    public static class AuthCredentialUses
    {
        /// <summary>The credential for the bot's own tokens, such as the Bot Framework token and <c>GetAppTokenAsync</c>.</summary>
        public const string Main = "main";

        /// <summary>The credential the file helpers get the SharePoint token with.</summary>
        public const string SharePoint = "sharepoint";
    }

    /// <summary>
    /// Values for the <c>auth.credential.kind</c> tag. Only the kind, never a secret, a path or a thumbprint.
    /// </summary>
    public static class AuthCredentialKinds
    {
        public const string ClientSecret = "client_secret";
        public const string Certificate = "certificate";
        public const string FederatedIdentity = "federated_identity";
        public const string ManagedIdentity = "managed_identity";
        public const string None = "none";

        /// <summary>An agentic app instance's own token, from the app's credentials through the agentic app token exchange.</summary>
        public const string AgenticApp = "agentic_app";
    }

    /// <summary>
    /// Values for the <c>auth.certificate.source</c> tag: where a certificate is loaded from.
    /// </summary>
    public static class AuthCertificateSources
    {
        public const string Pem = "pem";
        public const string Pfx = "pfx";
        public const string Base64 = "base64";
        public const string Store = "store";
        public const string KeyVault = "key_vault";
        public const string Other = "other";
    }

    /// <summary>
    /// Values for the <c>client.operation</c> tag, which represents the operation being performed by the SDK's <c>conversation</c> and <c>user_token</c> clients.
    /// </summary>
    public static class ClientOperations
    {
        public const string SendActivity = "sendActivity";
        public const string SendReplyChainActivity = "sendReplyChainActivity";
        public const string UpdateActivity = "updateActivity";
        public const string DeleteActivity = "deleteActivity";
        public const string GetConversationMembers = "getConversationMembers";
        public const string GetConversationMember = "getConversationMember";
        public const string GetConversations = "getConversations";
        public const string GetActivityMembers = "getActivityMembers";
        public const string CreateConversation = "createConversation";
        public const string GetConversationPagedMembers = "getConversationPagedMembers";
        public const string DeleteConversationMember = "deleteConversationMember";
        public const string SendConversationHistory = "sendConversationHistory";
        public const string UploadAttachment = "uploadAttachment";
        public const string AddReaction = "addReaction";
        public const string DeleteReaction = "deleteReaction";
        public const string GetTokenStatus = "getTokenStatus";
        public const string GetToken = "getToken";
        public const string GetSignInResource = "getSignInResource";
        public const string GetSignInUrl = "getSignInUrl";
        public const string ExchangeToken = "exchangeToken";
        public const string SignOutUser = "signOutUser";
        public const string GetAadTokens = "getAadTokens";
    }

    /// <summary>
    /// Values for the <c>client.name</c> tag, which represents the SDK's <c>conversation</c> and <c>user_token</c> clients.
    /// </summary>
    public static class Clients
    {
        public const string Conversation = "conversation";
        public const string UserToken = "user_token";
    }
}
