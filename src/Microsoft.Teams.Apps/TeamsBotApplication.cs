// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps.Clients;
using Microsoft.Teams.Apps.Diagnostics;
using Microsoft.Teams.Apps.OAuth;
using Microsoft.Teams.Apps.Routing;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.State;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Microsoft.Teams.Core.Http;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps;

/// <summary>
/// Teams-specific bot application.
/// </summary>
public class TeamsBotApplication : BotApplication
{
    private readonly TurnStateLoader? _stateLoader;
    private Uri? _lastServiceUrl;

    // AsyncLocal rather than an instance field: one application processes many activities concurrently, and each
    // turn's handlers must reach only their own capture. The capture is a mutable object so a value set deep inside
    // the pipeline is visible to ProcessWithInvokeResponseAsync after the async-local value is restored.
    private static readonly AsyncLocal<InvokeResponseCapture?> s_invokeResponseCapture = new();

    /// <summary>
    /// Gets the logger instance for this application, used by <see cref="Context{TActivity}.Log"/>.
    /// </summary>
    internal ILogger Logger { get; }

    /// <summary>
    /// Gets the router for dispatching Teams activities to registered routes.
    /// </summary>
    internal Router Router { get; }

    /// <summary>
    /// Determines whether any registered route matches the given activity.
    /// </summary>
    /// <param name="activity">The activity to check against registered routes.</param>
    /// <returns><c>true</c> if at least one route matches; otherwise, <c>false</c>.</returns>
    public bool HasMatchingRoute(CoreActivity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        TeamsActivity teamsActivity = TeamsActivity.FromActivity(activity);
        return Router.IsMatch(teamsActivity);
    }

    /// <summary>
    /// Gets the registry of OAuthFlow instances. Set by AddOAuthFlow.
    /// </summary>
    internal OAuthFlowRegistry? OAuthRegistry { get; set; }

    /// <summary>
    /// Gets Socket Mode lifecycle events and diagnostics, or <see langword="null"/> when Socket Mode is not enabled.
    /// Subscribe before starting the host to observe initial readiness.
    /// </summary>
    [Experimental("ExperimentalTeamsSocketMode")]
    public SocketMode.SocketModeObserver? SocketMode { get; internal set; }

    /// <summary>
    /// Gets a registered <see cref="OAuthFlow"/> by connection name.
    /// Use this to attach callbacks (<see cref="OAuthFlow.OnSignInComplete"/>, <see cref="OAuthFlow.OnSignInFailure"/>)
    /// to flows that were configured via <see cref="TeamsBotApplicationOptions.AddOAuthFlow"/>.
    /// </summary>
    /// <param name="connectionName">The OAuth connection name.</param>
    /// <returns>The <see cref="OAuthFlow"/> instance.</returns>
    /// <exception cref="InvalidOperationException">No flow is registered for the given connection name.</exception>
    public OAuthFlow GetOAuthFlow(string connectionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);

        OAuthFlow? flow = OAuthRegistry?.Resolve(connectionName);
        if (flow is null)
        {
            IEnumerable<string> registered = OAuthRegistry?.GetRegisteredConnectionNames() ?? [];
            throw new InvalidOperationException(
                $"No OAuthFlow registered for connection '{connectionName}'. " +
                $"Registered connections: [{string.Join(", ", registered)}].");
        }

        return flow;
    }

    /// <summary>
    /// Gets the hierarchical API facade for Teams operations.
    /// </summary>
    /// <remarks>
    /// This property provides a structured API for accessing Teams operations through a hierarchy:
    /// <list type="bullet">
    /// <item><c>Api.Conversations</c> - Conversation operations, including activities, members, and reactions</item>
    /// <item><c>Api.UserToken</c> - User token operations (OAuth SSO, sign-in resources)</item>
    /// <item><c>Api.Teams</c> - Team operations (get details, channels)</item>
    /// <item><c>Api.Meetings</c> - Meeting operations (get info, participant, notifications)</item>
    /// <item><c>Api.Batch</c> - Batch messaging operations</item>
    /// </list>
    /// </remarks>
    public virtual ApiClient Api { get; }

    /// <summary>
    /// Opens byte streams for inbound files, backing <c>ctx.Files</c>. Registered as a typed client by the hosting
    /// extensions, so its <see cref="HttpClient"/> is factory-managed.
    /// </summary>
    internal Files.FileDownloader FileDownloader { get; set; }

    /// <summary>
    /// Acquires Graph tokens for the inbound-file path.
    /// Null when the app was built outside the hosting extensions, in which case a file that can only be reached through Graph reports no credential rather than failing late.
    /// <para>Back-filled by the hosting extensions after construction rather than injected through the constructor.
    /// That is the ONLY wiring path: a custom subclass forwards only the arguments it declares, so a constructor parameter would reach the base class and never a subclass, leaving the Agentic User file path silently dead for anyone who subclasses. One path serves both.</para>
    /// </summary>
    internal BotTokenProvider? TokenProvider { get; set; }

    /// <summary>Graph host root the inbound-file path resolves drive items against, from <c>BotFramework:GraphBaseUrl</c>. Null uses the public cloud.</summary>
    internal Uri? GraphBaseUrl { get; }

    /// <summary>The Graph scope derived from <see cref="GraphBaseUrl"/>. Derived rather than configured so the host and the audience cannot disagree.</summary>
    private string GraphScope => $"{(GraphBaseUrl ?? Files.GraphShare.DefaultBaseUrlRoot).ToString().TrimEnd('/')}/.default";

    /// <summary>The app's <see cref="TeamsBotApplicationOptions.ReplyMode"/> setting, read by the context's <c>ReplyAsync</c> when a call passes no mode. See <see cref="Apps.ReplyMode"/>.</summary>
    internal ReplyMode ReplyMode { get; }

    /// <summary>
    /// Initializes a new <see cref="TeamsBotApplication"/> without a file downloader.
    /// <para>Preserves the exact signature shipped in 2.1.0. C# bakes optional arguments into the CALLER, so an
    /// assembly compiled against 2.1.0 emits a call to this five-parameter form. Without it that call resolves to
    /// nothing at runtime and throws <c>MissingMethodException</c>, which recompiling the consuming app cannot fix
    /// when the offending IL is inside a third-party library built against the older version.</para>
    /// <para>Hidden from IntelliSense because it is a compatibility shim rather than an API to choose. New code should
    /// use the constructor that accepts a file downloader.</para>
    /// </summary>
    /// <param name="teamsApiClient">The Teams API facade. Also carries the underlying Core conversation and user-token clients.</param>
    /// <param name="httpContextAccessor">Accessor used to write invoke responses back to the current HTTP request.</param>
    /// <param name="logger">Logger used by the bot and exposed as <see cref="Context{TActivity}.Log"/>.</param>
    /// <param name="options">Optional Teams bot options (AppId, OAuth flows, etc.).</param>
    /// <param name="stateLoader">Optional state loader for per-turn state management. Injected automatically when <c>UseState()</c> is configured.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public TeamsBotApplication(
        ApiClient teamsApiClient,
        IHttpContextAccessor httpContextAccessor,
        ILogger<TeamsBotApplication> logger,
        TeamsBotApplicationOptions? options,
        TurnStateLoader? stateLoader)
        : this(teamsApiClient, httpContextAccessor, logger, options, stateLoader, fileDownloader: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="TeamsBotApplication"/>.
    /// </summary>
    /// <param name="teamsApiClient">The Teams API facade. Also carries the underlying Core conversation and user-token clients.</param>
    /// <param name="httpContextAccessor">Accessor used to write invoke responses back to the current HTTP request.</param>
    /// <param name="logger">Logger used by the bot and exposed as <see cref="Context{TActivity}.Log"/>.</param>
    /// <param name="options">Optional Teams bot options (AppId, OAuth flows, etc.).</param>
    /// <param name="stateLoader">Optional state loader for per-turn state management. Injected automatically when <c>UseState()</c> is configured.</param>
    /// <param name="fileDownloader">Optional downloader used to fetch inbound file bytes. Injected automatically by the hosting extensions.</param>
    /// <example>
    /// <code>
    /// public class MyBot : TeamsBotApplication
    /// {
    ///     public MyBot(ApiClient api, IHttpContextAccessor accessor, ILogger&lt;MyBot&gt; logger, TeamsBotApplicationOptions? options = null)
    ///         : base(api, accessor, logger, options)
    ///     {
    ///         this.OnMessage(async (ctx, ct) =>
    ///             await ctx.SendAsync("Hello!", ct));
    ///     }
    /// }
    /// </code>
    /// </example>
    public TeamsBotApplication(
        ApiClient teamsApiClient,
        IHttpContextAccessor httpContextAccessor,
        ILogger<TeamsBotApplication> logger,
        TeamsBotApplicationOptions? options = null,
        TurnStateLoader? stateLoader = null,
        Files.FileDownloader? fileDownloader = null)
        : base(
            (teamsApiClient ?? throw new ArgumentNullException(nameof(teamsApiClient))).ConversationClient,
            teamsApiClient.UserTokenClient,
            logger,
            options)
    {
        _stateLoader = stateLoader;
        Api = teamsApiClient;
        Logger = logger;
        Router = new Router(logger);
        FileDownloader = fileDownloader ?? Files.FileDownloader.CreateDefault();
        GraphBaseUrl = options?.GraphBaseUrl;
        ReplyMode = options?.ReplyMode ?? ReplyMode.Combined;

        if (options is not null)
        {
            foreach (TeamsBotApplicationOptions.OAuthFlowDescriptor descriptor in options.OAuthFlows)
            {
                this.AddOAuthFlow(descriptor.Options);
            }
        }

        OnActivity = async (activity, cancellationToken) =>
        {
            logger.LogDebug("OnActivity invoked for activity: Id={Id}", activity.Id);
            TeamsActivity teamsActivity = TeamsActivity.FromActivity(activity);

            // Cache the service URL for proactive messaging
            if (teamsActivity.ServiceUrl is not null)
            {
                _lastServiceUrl = teamsActivity.ServiceUrl;
            }

            Context<TeamsActivity> defaultContext = new(this, teamsActivity);

            // Load per-turn state if configured
            string? conversationId = teamsActivity.Conversation?.Id;
            if (_stateLoader is not null && !string.IsNullOrEmpty(conversationId))
            {
                TurnStateContainer stateContainer = await _stateLoader.LoadAsync(conversationId, teamsActivity.From?.Id, cancellationToken).ConfigureAwait(false);
                stateContainer.SetDeleteDelegate(ct => _stateLoader.DeleteAsync(conversationId, teamsActivity.From?.Id, ct));
                defaultContext.State = stateContainer;
            }

            // Agent365: set baggage (user.id, user.email, agent details, etc.) for all
            // child spans.
            using IDisposable baggageScope = new TeamsBaggageBuilder()
                .FromTeamsContext(defaultContext)
                .Build();

            try
            {
                if (teamsActivity.Type != TeamsActivityTypes.Invoke)
                {
                    await Router.DispatchAsync(defaultContext, cancellationToken).ConfigureAwait(false);
                }
                else // invokes
                {
                    InvokeResponse invokeResponse = await Router.DispatchWithReturnAsync(defaultContext, cancellationToken).ConfigureAwait(false);
                    HttpContext? httpContext = httpContextAccessor.HttpContext;
                    if (invokeResponse is not null && TryCaptureInvokeResponse(invokeResponse))
                    {
                        logger.LogDebug("Returning invoke response with status {Status} to the transport", invokeResponse.Status);
                    }
                    else if (httpContext is not null && invokeResponse is not null)
                    {
                        httpContext.Response.StatusCode = invokeResponse.Status;
                        logger.LogDebug("Sending invoke response with status {Status}", invokeResponse.Status);
                        logger.LogTrace("Sending invoke response with status {Status} and Body {Body}", invokeResponse.Status, invokeResponse.Body);
                        if (invokeResponse.Body is not null)
                        {
                            await httpContext.Response.WriteAsJsonAsync(invokeResponse.Body, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                // Save dirty state back to the cache
                if (_stateLoader is not null && defaultContext.HasState)
                {
                    await _stateLoader.SaveAsync(defaultContext.State, conversationId!, teamsActivity.From?.Id, cancellationToken).ConfigureAwait(false);
                    defaultContext.State.Complete();
                }
            }
        };
        logger.LogDebug("TeamsBotApplication version {Version}", Version);
    }

    /// <summary>
    /// Processes an activity from a non-HTTP transport (such as Socket Mode) and returns its invoke response,
    /// instead of writing it to the current <see cref="HttpContext"/>.
    /// </summary>
    /// <param name="activity">The activity to process.</param>
    /// <param name="user">The authenticated caller, or <see langword="null"/> when the transport has no per-activity principal.</param>
    /// <param name="correlationVector">Optional correlation vector used for logging.</param>
    /// <param name="cancellationToken">Reserved for the caller's cancellation. A dedicated timeout governs activity processing.</param>
    /// <returns>The invoke response produced by the turn, or <see langword="null"/> when there is none (for example, a non-invoke activity).</returns>
    internal async Task<InvokeResponse?> ProcessWithInvokeResponseAsync(CoreActivity activity, ClaimsPrincipal? user, string? correlationVector, CancellationToken cancellationToken = default)
    {
        InvokeResponseCapture capture = new(this);
        s_invokeResponseCapture.Value = capture;
        try
        {
            await ProcessAsync(activity, user, correlationVector, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            capture.Close();
        }

        return capture.Response;
    }

    private bool TryCaptureInvokeResponse(InvokeResponse response)
    {
        InvokeResponseCapture? capture = s_invokeResponseCapture.Value;
        return capture is not null && ReferenceEquals(capture.Owner, this) && capture.TrySet(response);
    }

    private sealed class InvokeResponseCapture(TeamsBotApplication owner)
    {
        private readonly object _gate = new();
        private bool _closed;

        public TeamsBotApplication Owner { get; } = owner;

        public InvokeResponse? Response { get; private set; }

        public bool TrySet(InvokeResponse response)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return false;
                }

                Response = response;
                return true;
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
            }
        }
    }
    /// <summary>
    /// Acquires a Graph token for the app itself, reading with application permissions.
    /// </summary>
    /// <param name="tenantId">Tenant the inbound activity arrived in, so a multi-tenant app reads in the tenant the file lives in rather than its own. <c>null</c> leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    internal Task<string?> GetAppGraphTokenAsync(string? tenantId = null, CancellationToken cancellationToken = default)
        => TokenProvider?.GetAppTokenAsync(GraphScope, tenantId, cancellationToken) ?? Task.FromResult<string?>(null);

    /// <summary>
    /// Acquires the app-only token sent to SharePoint with a file's download URL. It never comes from a client secret, because SharePoint doesn't support tokens issued for a client secret for file downloads.
    /// <para>Only the download helpers call this, so the token provider warns once when the SharePoint credential fails for a download.</para>
    /// </summary>
    /// <param name="scope">The SharePoint scope to request, e.g. <c>https://contoso.sharepoint.com/.default</c>.</param>
    /// <param name="tenantId">Tenant to acquire against. <c>null</c> leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    internal Task<string?> GetSharePointTokenAsync(string scope, string? tenantId, CancellationToken cancellationToken = default)
        => TokenProvider?.GetSharePointTokenForDownloadAsync(scope, tenantId, cancellationToken) ?? Task.FromResult<string?>(null);

    /// <summary>
    /// The kind of credential <see cref="GetSharePointTokenAsync"/> uses, for telemetry. <c>none</c> when the app has no token provider, so no token is requested.
    /// </summary>
    internal Task<string?> GetSharePointCredentialKindAsync()
        => TokenProvider?.GetSharePointCredentialKindAsync() ?? Task.FromResult<string?>(Telemetry.AuthCredentialKinds.None);

    /// <summary>
    /// Acquires an agentic app instance's own app-only SharePoint token, sent with a file's download URL on that agentic app instance's turn. Never the bot's token.
    /// </summary>
    /// <param name="scope">The SharePoint scope to request, e.g. <c>https://contoso.sharepoint.com/.default</c>.</param>
    /// <param name="agenticAppId">The agentic app instance's agentic app ID.</param>
    /// <param name="tenantId">Tenant to acquire against. <c>null</c> leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    internal Task<string?> GetAgenticSharePointTokenAsync(string scope, string agenticAppId, string? tenantId, CancellationToken cancellationToken = default)
        => TokenProvider?.GetAgenticAppTokenAsync(agenticAppId, scope, tenantId, cancellationToken) ?? Task.FromResult<string?>(null);

    /// <summary>
    /// Acquires a Graph token for an Agentic User, via the federated identity exchange the token provider already performs.
    /// <para>Separate from <see cref="GetAppGraphTokenAsync"/> because the identity differs, not merely the scope: this reads as the agent, so it sees what was shared with the agent rather than everything the app may read.</para>
    /// </summary>
    /// <param name="identity">The agentic identity to act as.</param>
    /// <param name="tenantId">The activity's tenant, used when <paramref name="identity"/> carries none. When both are absent, the configured tenant is used, and the acquisition fails when none is configured.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    internal Task<string?> GetAgenticGraphTokenAsync(AgenticIdentity identity, string? tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);

        // A blueprint-level identity legitimately has this shape. There is no agentic user to mint a token for, so the file path must report no credential rather than silently reading as the app.
        if (string.IsNullOrEmpty(identity.AgenticAppId) || string.IsNullOrEmpty(identity.AgenticUserId))
        {
            return Task.FromResult<string?>(null);
        }

        string? tenant = string.IsNullOrEmpty(identity.TenantId) ? tenantId : identity.TenantId;

        if (string.IsNullOrEmpty(tenant) && TokenProvider?.HasConfiguredTenant == false)
        {
            return Task.FromException<string?>(new InvalidOperationException("tenantId is required to get an agentic user token"));
        }

        return TokenProvider?.GetAgenticUserTokenAsync(identity, GraphScope, tenant, cancellationToken) ?? Task.FromResult<string?>(null);
    }

    private const string BotApiAgenticScope = "https://botapi.skype.com/.default";
    private const string BotApiAppScope = "https://api.botframework.com/.default";

    /// <summary>
    /// Whether the turn's Bot API calls are made as the Agentic User rather than the app.
    /// <para>Mirrors the branch the outbound Bot API handler takes, so the inline image token belongs to the same identity as the turn's API client.</para>
    /// <para>An Agentic User ID that is not a GUID still reads as the Agentic User, so no app token is acquired for it; the agentic acquisition then reports no token.</para>
    /// </summary>
    /// <param name="identity">The agentic identity on the inbound activity's recipient, or <c>null</c> for an ordinary bot.</param>
    internal static bool ReadsBotApiAsAgenticUser(AgenticIdentity? identity)
        => identity is not null
            && !string.IsNullOrEmpty(identity.AgenticAppId)
            && !string.IsNullOrEmpty(identity.AgenticUserId);

    /// <summary>
    /// Acquires the turn's Bot API token, the one its API client sends, for reading inline images.
    /// </summary>
    /// <param name="identity">The agentic identity on the inbound activity's recipient, or <c>null</c> for an ordinary bot.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    internal Task<string?> GetBotApiTokenAsync(AgenticIdentity? identity, CancellationToken cancellationToken = default)
    {
        if (TokenProvider is null)
        {
            return Task.FromResult<string?>(null);
        }

        return ReadsBotApiAsAgenticUser(identity)
            ? TokenProvider.GetAgenticUserTokenAsync(identity!, BotApiAgenticScope, cancellationToken)
            : TokenProvider.GetAppTokenAsync(BotApiAppScope, tenantId: null, cancellationToken);
    }

    // ==================== Proactive Messaging ====================

    /// <summary>
    /// Sends a text message proactively to a conversation.
    /// </summary>
    /// <param name="conversationId">The conversation ID to send to.
    /// The activity is sent to exactly this id.
    /// To reply in a reply chain (thread), use <see cref="ReplyAsync(string, string, TeamsActivityInput, Uri?, AgenticIdentity?, CancellationToken)"/>.</param>
    /// <param name="text">The text to send.</param>
    /// <param name="serviceUrl">The service URL. If null, uses the last-seen service URL from an incoming activity.</param>
    /// <param name="agenticIdentity">The agentic identity for user-delegated token acquisition. Extract from the inbound activity's <see cref="CoreActivity.Recipient"/> via <see cref="ChannelAccount.GetAgenticIdentity"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The response from the send operation.</returns>
    public Task<SendActivityResponse?> SendAsync(string conversationId, string text, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        MessageActivityInput activity = new MessageActivityInput()
            .WithText(text);

        return SendAsync(conversationId, activity, serviceUrl, agenticIdentity, cancellationToken);
    }

    /// <summary>
    /// Sends an activity proactively to a conversation. When the activity carries a recipient marked as
    /// targeted (<see cref="ChannelAccount.IsTargeted"/>), it is sent as a targeted message visible only to that recipient.
    /// </summary>
    /// <param name="conversationId">The conversation ID to send to.
    /// The activity is sent to exactly this id.
    /// To reply in a reply chain (thread), use <see cref="ReplyAsync(string, string, TeamsActivityInput, Uri?, AgenticIdentity?, CancellationToken)"/>.</param>
    /// <param name="activity">The activity to send.</param>
    /// <param name="serviceUrl">The service URL. If null, uses the last-seen service URL from an incoming activity.</param>
    /// <param name="agenticIdentity">The agentic identity for user-delegated token acquisition. Extract from the inbound activity's <see cref="CoreActivity.Recipient"/> via <see cref="ChannelAccount.GetAgenticIdentity"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The response from the send operation.</returns>
    public Task<SendActivityResponse?> SendAsync(string conversationId, TeamsActivityInput activity, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);

        Uri resolvedUrl = serviceUrl ?? _lastServiceUrl
            ?? throw new InvalidOperationException("No service URL available. Either pass a serviceUrl parameter or ensure the bot has received at least one activity.");

        return SendActivityAsync(
            conversationId,
            activity,
            resolvedUrl,
            isTargeted: activity.Recipient?.IsTargeted ?? false,
            agenticIdentity: agenticIdentity,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Sends a text message proactively as a reply in a reply chain (thread).
    /// Posts to the reply chain (thread) of the message <paramref name="messageId"/>, in the chat or channel <paramref name="conversationId"/>.
    /// </summary>
    /// <remarks>
    /// There is no fallback to another route, so every error from the service propagates, including HTTP 404 and 400.
    /// The SDK does not state where a client shows the message in a group chat.
    /// </remarks>
    /// <param name="conversationId">The id of the chat or channel: <c>channelData.chat.id</c> or <c>channelData.channel.id</c>, not <c>conversation.id</c>.</param>
    /// <param name="messageId">The id of the message at the root of the reply chain: <c>channelData.replyChain.id</c>.</param>
    /// <param name="text">The text to send.</param>
    /// <param name="serviceUrl">The service URL. If null, uses the last-seen service URL from an incoming activity.</param>
    /// <param name="agenticIdentity">The agentic identity for user-delegated token acquisition. Extract from the inbound activity's <see cref="CoreActivity.Recipient"/> via <see cref="ChannelAccount.GetAgenticIdentity"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The response from the send operation.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="conversationId"/> or <paramref name="messageId"/> is null, empty or whitespace.</exception>
    public Task<SendActivityResponse?> ReplyAsync(string conversationId, string messageId, string text, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        MessageActivityInput activity = new MessageActivityInput()
            .WithText(text);

        return ReplyAsync(conversationId, messageId, activity, serviceUrl, agenticIdentity, cancellationToken);
    }

    /// <summary>
    /// Sends an activity proactively as a reply in a reply chain (thread).
    /// Posts to the reply chain (thread) of the message <paramref name="messageId"/>, in the chat or channel <paramref name="conversationId"/>.
    /// When the activity carries a recipient marked as targeted (<see cref="ChannelAccount.IsTargeted"/>), it is sent as a targeted message visible only to that recipient.
    /// </summary>
    /// <remarks>
    /// There is no fallback to another route, so every error from the service propagates, including HTTP 404 and 400.
    /// The SDK does not state where a client shows the message in a group chat.
    /// </remarks>
    /// <param name="conversationId">The id of the chat or channel: <c>channelData.chat.id</c> or <c>channelData.channel.id</c>, not <c>conversation.id</c>.</param>
    /// <param name="messageId">The id of the message at the root of the reply chain: <c>channelData.replyChain.id</c>.</param>
    /// <param name="activity">The activity to send.</param>
    /// <param name="serviceUrl">The service URL. If null, uses the last-seen service URL from an incoming activity.</param>
    /// <param name="agenticIdentity">The agentic identity for user-delegated token acquisition. Extract from the inbound activity's <see cref="CoreActivity.Recipient"/> via <see cref="ChannelAccount.GetAgenticIdentity"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The response from the send operation.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="conversationId"/> or <paramref name="messageId"/> is null, empty or whitespace.</exception>
    public Task<SendActivityResponse?> ReplyAsync(string conversationId, string messageId, TeamsActivityInput activity, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);

        return ReplyCoreAsync(conversationId, messageId, activity, activity.Recipient?.IsTargeted ?? false, serviceUrl, agenticIdentity, cancellationToken);
    }

    private Task<SendActivityResponse?> ReplyCoreAsync(string conversationId, string messageId, CoreActivityInput activity, bool isTargeted, Uri? serviceUrl, AgenticIdentity? agenticIdentity, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

        Uri resolvedUrl = serviceUrl ?? _lastServiceUrl
            ?? throw new InvalidOperationException("No service URL available. Either pass a serviceUrl parameter or ensure the bot has received at least one activity.");

        BotRequestContext? requestContext = BotRequestContext.FromAgenticIdentity(agenticIdentity);

#pragma warning disable ExperimentalTeamsThreading // the stable reply method calls the reply chain route
        return ConversationClient.SendReplyChainActivityAsync(
            conversationId,
            messageId,
            activity,
            resolvedUrl,
            isTargeted: isTargeted,
            requestContext: requestContext,
            cancellationToken: cancellationToken);
#pragma warning restore ExperimentalTeamsThreading
    }

    /// <inheritdoc cref="SendAsync(string, string, Uri?, AgenticIdentity?, CancellationToken)"/>
    [Obsolete("Use SendAsync instead.")]
    public Task<SendActivityResponse?> Send(string conversationId, string text, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
        => SendAsync(conversationId, text, serviceUrl, agenticIdentity, cancellationToken);

    /// <inheritdoc cref="SendAsync(string, TeamsActivityInput, Uri?, AgenticIdentity?, CancellationToken)"/>
    [Obsolete("Use SendAsync with a TeamsActivityInput built via new MessageActivityInput() instead.")]
    public Task<SendActivityResponse?> Send(string conversationId, TeamsActivity activity, Uri? serviceUrl = null, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        Uri resolvedUrl = serviceUrl ?? _lastServiceUrl
            ?? throw new InvalidOperationException("No service URL available. Either pass a serviceUrl parameter or ensure the bot has received at least one activity.");
        return SendActivityAsync(conversationId, CoreActivityInput.FromActivity(activity), resolvedUrl, agenticIdentity: agenticIdentity, cancellationToken: cancellationToken);
    }

    /// <inheritdoc cref="ReplyAsync(string, string, string, Uri?, AgenticIdentity?, CancellationToken)"/>
    [Obsolete("Use ReplyAsync instead.")]
    public Task<SendActivityResponse?> Reply(string conversationId, string messageId, string text, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
        => ReplyAsync(conversationId, messageId, text, null, agenticIdentity, cancellationToken);

    /// <inheritdoc cref="ReplyAsync(string, string, TeamsActivityInput, Uri?, AgenticIdentity?, CancellationToken)"/>
    [Obsolete("Use ReplyAsync with a TeamsActivityInput built via new MessageActivityInput() instead.")]
    public Task<SendActivityResponse?> Reply(string conversationId, string messageId, TeamsActivity activity, AgenticIdentity? agenticIdentity = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return ReplyCoreAsync(conversationId, messageId, CoreActivityInput.FromActivity(activity), isTargeted: false, serviceUrl: null, agenticIdentity, cancellationToken);
    }

    /// <summary>
    /// NuGet package version
    /// </summary>
    public static new string Version => ThisAssembly.NuGetPackageVersion;
}
