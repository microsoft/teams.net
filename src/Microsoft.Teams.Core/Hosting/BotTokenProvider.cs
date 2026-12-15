// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Core.Hosting;

/// <summary>
/// Acquires access tokens for the bot's own identity, or for an Agentic User the bot is acting as, backed by the same Microsoft.Identity.Web provider and named MSAL options the outbound HTTP pipeline uses.
/// <para>The same acquisition <see cref="BotAuthenticationHandler"/> performs on every outbound Bot Framework call, reachable by a caller that is not an HTTP pipeline. The scope is a parameter rather than a constant: the underlying Microsoft.Identity.Web call is resource-agnostic, and the only thing that varies per resource is which scope is asked for.</para>
/// <para><b>A concrete class rather than an interface, deliberately.</b> This SDK's public surface is concrete types; the only two public interfaces it has are extension points a consumer implements, and this is not one. Nothing outside the SDK supplies token acquisition, and anyone who wants to control it can inject the already-public <see cref="IAuthorizationHeaderProvider"/> this is built from. Shipping a class rather than an interface also leaves the shape free to change without breaking an implementor.</para>
/// </summary>
/// <param name="authorizationHeaderProvider">The authorization header provider for acquiring tokens.</param>
/// <param name="authenticationOptionsName">The name of the MSAL configuration options to use for token acquisition. Defaults to "AzureAd".</param>
/// <param name="managedIdentityOptions">Optional managed identity options monitor, applied on the same terms as the outbound pipeline applies it.</param>
public sealed class BotTokenProvider(
    IAuthorizationHeaderProvider authorizationHeaderProvider,
    string? authenticationOptionsName = null,
    IOptionsMonitor<ManagedIdentityOptions>? managedIdentityOptions = null)
{
    private static readonly string[] s_sharePointHostSuffixes = [".sharepoint.com", ".sharepoint.us", ".sharepoint-mil.us", ".sharepoint.cn"];

    private const string NoTokenReturned = "no token was returned";

    private readonly IAuthorizationHeaderProvider _authorizationHeaderProvider = authorizationHeaderProvider ?? throw new ArgumentNullException(nameof(authorizationHeaderProvider));

    private int _warnedAppTokenClientSecretSharePoint;
    private int _warnedDownloadWithoutSharePointToken;

    /// <summary>
    /// The named MSAL options, read to tell whether the bot has a credential for file downloads before a SharePoint token is requested.
    /// <c>null</c> when built outside the SDK's registration, in which case the request is made and Microsoft.Identity.Web reports any failure.
    /// </summary>
    internal IOptionsMonitor<MicrosoftIdentityApplicationOptions>? ApplicationOptions { get; init; }

    /// <summary>Whether the named MSAL options configure a tenant. <c>null</c> when built outside the SDK's registration, where the options can't be read.</summary>
    internal bool? HasConfiguredTenant => ApplicationOptions is null ? null : !string.IsNullOrEmpty(ApplicationOptions.Get(OptionsName).TenantId);

    internal ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>
    /// The section's startup credential check, run on the first SharePoint token request if the host never ran it. <c>null</c> when built outside the SDK's registration.
    /// </summary>
    internal CredentialCheck? CredentialCheck { get; init; }

    /// <summary>Acquire an app-only token for the given scope.</summary>
    /// <remarks>SharePoint doesn't support tokens issued for a client secret for file downloads. If this returns one for a SharePoint scope, it logs a warning once. To download a file, use the file helpers instead.</remarks>
    /// <param name="scope">The resource scope to request, e.g. <c>https://graph.microsoft.com/.default</c>.</param>
    /// <param name="tenantId">Tenant to acquire against, overriding the one the named MSAL options configure. Pass the tenant the work is being done in, which for a multi-tenant app is not the app's own. <c>null</c> leaves the configured authority alone, which is what a single-tenant app wants.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    /// <returns>The bearer token without its scheme prefix.</returns>
    public async Task<string?> GetAppTokenAsync(string scope, string? tenantId = null, CancellationToken cancellationToken = default)
    {
        AuthorizationHeaderProviderOptions options = CreateOptions(OptionsName, managedIdentityOptions, out _);

        // Left unset rather than defaulted, so a single-tenant app keeps the authority its configuration already
        // resolves. Setting one here would override that, which is only right when the caller knows better.
        if (!string.IsNullOrEmpty(tenantId))
        {
            options.AcquireTokenOptions.Tenant = tenantId;
        }

        string token = StripScheme(await _authorizationHeaderProvider
            .CreateAuthorizationHeaderForAppAsync(scope, options, cancellationToken)
            .ConfigureAwait(false));

        NoteClientSecretTokenForSharePoint(scope, token);

        return token;
    }

    /// <summary>
    /// Acquire a user-delegated token for an Agentic User, through the federated identity exchange.
    /// <para>Reads as the agent rather than as the app, so it sees what was shared with the agent rather than everything the app may read.</para>
    /// </summary>
    /// <param name="identity">The agentic identity to act as. Returns <c>null</c> when it does not name both an agentic app and an agentic user, which is the shape a blueprint-level identity has.</param>
    /// <param name="scope">The resource scope to request, e.g. <c>https://graph.microsoft.com/.default</c>.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    /// <returns>The bearer token without its scheme prefix, or <c>null</c> when the identity cannot back one.</returns>
    // No tenant override, matching the outbound pipeline's agentic acquisition.
    public Task<string?> GetAgenticUserTokenAsync(AgenticIdentity identity, string scope, CancellationToken cancellationToken = default)
        => GetAgenticUserTokenAsync(identity, scope, tenantId: null, cancellationToken);

    /// <summary>
    /// Acquire a user-delegated token for an Agentic User in <paramref name="tenantId"/>, through the federated identity exchange.
    /// <para>Internal: the file helpers use it to read files in the tenant the agentic user's turn belongs to.</para>
    /// </summary>
    /// <param name="identity">The agentic identity to act as. Returns <c>null</c> when it does not name both an agentic app and an agentic user, which is the shape a blueprint-level identity has.</param>
    /// <param name="scope">The resource scope to request, e.g. <c>https://graph.microsoft.com/.default</c>.</param>
    /// <param name="tenantId">Tenant to acquire against. <c>null</c> or empty leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    /// <returns>The bearer token without its scheme prefix, or <c>null</c> when the identity cannot back one.</returns>
    internal async Task<string?> GetAgenticUserTokenAsync(AgenticIdentity identity, string scope, string? tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (string.IsNullOrEmpty(identity.AgenticAppId)
            || string.IsNullOrEmpty(identity.AgenticUserId)
            || !Guid.TryParse(identity.AgenticUserId, out Guid agenticUserGuid))
        {
            return null;
        }

        AuthorizationHeaderProviderOptions options = CreateOptions(OptionsName, managedIdentityOptions, out _);
        options.WithAgentUserIdentity(identity.AgenticAppId, agenticUserGuid);

        if (!string.IsNullOrEmpty(tenantId))
        {
            options.AcquireTokenOptions.Tenant = tenantId;
        }

        return StripScheme(await _authorizationHeaderProvider
            .CreateAuthorizationHeaderAsync([scope], options, null, cancellationToken)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Acquire an app-only token for an agentic app instance, as itself: the app's credentials get a token exchange assertion for the agentic app instance, which then uses it to get its own token for the scope.
    /// <para>Internal: only the file helpers use it, to send an agentic app instance's own SharePoint token to a personal file's download URL. The bot's token is never used in its place.</para>
    /// </summary>
    /// <param name="agenticAppId">The agentic app instance's agentic app ID. Returns <c>null</c> when it is empty.</param>
    /// <param name="scope">The resource scope to request, e.g. <c>https://contoso.sharepoint.com/.default</c>.</param>
    /// <param name="tenantId">Tenant to acquire against. Pass the tenant the file lives in. <c>null</c> leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    /// <returns>The bearer token without its scheme prefix, or <c>null</c> when there is no agentic app ID.</returns>
    internal async Task<string?> GetAgenticAppTokenAsync(string agenticAppId, string scope, string? tenantId = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(agenticAppId))
        {
            return null;
        }

        AuthorizationHeaderProviderOptions options = CreateOptions(OptionsName, managedIdentityOptions, out _);
        options.WithAgentIdentity(agenticAppId);

        if (!string.IsNullOrEmpty(tenantId))
        {
            options.AcquireTokenOptions.Tenant = tenantId;
        }

        return StripScheme(await _authorizationHeaderProvider
            .CreateAuthorizationHeaderForAppAsync(scope, options, cancellationToken)
            .ConfigureAwait(false));
    }

    private string OptionsName => authenticationOptionsName ?? BotConfig.DefaultSectionName;

    /// <summary>
    /// The named MSAL options SharePoint tokens are acquired with: the bot's own options with the client secrets left out.
    /// </summary>
    /// <param name="optionsName">The bot's named MSAL options, which is also its configuration section name.</param>
    internal static string SharePointOptionsName(string optionsName) => optionsName + ".SharePoint";

    /// <summary>
    /// Acquire the app-only token sent to SharePoint with a file's download URL.
    /// <para>SharePoint doesn't support tokens issued for a client secret for file downloads. This never uses one. It uses the bot's certificate, federated identity credential or managed identity,
    /// even when a client secret is configured next to it and used for other tokens. It acquires with the named MSAL options <c>{name}.SharePoint</c>, which the SDK
    /// binds from the bot's configuration section with the client secrets left out.</para>
    /// <para>Internal: developers get SharePoint tokens through the file helpers, never directly.</para>
    /// </summary>
    /// <param name="scope">The SharePoint scope to request, e.g. <c>https://contoso.sharepoint.com/.default</c>.</param>
    /// <param name="tenantId">Tenant to acquire against. Pass the tenant the file lives in. <c>null</c> leaves the configured authority alone.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    /// <returns>The bearer token without its scheme prefix, or <c>null</c> when the bot has no credential for file downloads.</returns>
    internal Task<string?> GetSharePointTokenAsync(string scope, string? tenantId = null, CancellationToken cancellationToken = default)
        => AcquireSharePointTokenAsync(scope, tenantId, forDownload: false, cancellationToken);

    /// <summary>
    /// <see cref="GetSharePointTokenAsync"/> for the file download helpers. The first time the SharePoint credential throws or returns nothing,
    /// this also warns that the download had no token, so only a pre-authorized download URL is fetched.
    /// </summary>
    internal Task<string?> GetSharePointTokenForDownloadAsync(string scope, string? tenantId, CancellationToken cancellationToken = default)
        => AcquireSharePointTokenAsync(scope, tenantId, forDownload: true, cancellationToken);

    /// <summary>
    /// The kind of credential the SharePoint options use, for telemetry: <c>managed_identity</c>, <c>certificate</c>, <c>federated_identity</c> or <c>none</c>.
    /// Runs the credential check first, so a certificate that didn't load is passed over. See <see cref="CredentialCheck.SharePointEntryOf"/> for which entry that is.
    /// <c>null</c> when built outside the SDK's registration.
    /// </summary>
    internal async Task<string?> GetSharePointCredentialKindAsync()
    {
        await RunCredentialCheckAsync(CancellationToken.None).ConfigureAwait(false);

        string optionsName = SharePointOptionsName(OptionsName);
        CreateOptions(optionsName, managedIdentityOptions, out ManagedIdentityOptions? managedIdentity);

        if (managedIdentity is not null)
        {
            return Telemetry.AuthCredentialKinds.ManagedIdentity;
        }

        return ApplicationOptions?.Get(optionsName) is { } options
            ? CredentialCheck.KindOf(CredentialCheck.SharePointEntryOf(options, loaded: CredentialCheck?.Completed == true))
            : null;
    }

    private async Task<string?> AcquireSharePointTokenAsync(string scope, string? tenantId, bool forDownload, CancellationToken cancellationToken)
    {
        // The check can wait on a certificate load, so a caller that gives up meanwhile isn't held until it ends. The check still finishes on its own.
        await RunCredentialCheckAsync(cancellationToken).ConfigureAwait(false);

        string optionsName = SharePointOptionsName(OptionsName);

        // The startup check has already said there's no credential for SharePoint.
        if (!HasSharePointCredential(optionsName))
        {
            return null;
        }

        if (!forDownload)
        {
            return await AcquireWithSharePointOptionsAsync(optionsName, scope, tenantId, cancellationToken).ConfigureAwait(false);
        }

        string token;

        try
        {
            token = await AcquireWithSharePointOptionsAsync(optionsName, scope, tenantId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            WarnDownloadWithoutSharePointToken(optionsName, FailureReason(optionsName, ex));
            throw;
        }

        if (string.IsNullOrEmpty(token))
        {
            WarnDownloadWithoutSharePointToken(optionsName, NoTokenReturned);
        }

        return token;
    }

    /// <summary>
    /// Whether a scope is for SharePoint: SharePoint's app id, with or without <c>api://</c>, or an http(s) URL on a SharePoint host such as <c>contoso.sharepoint.com</c>.
    /// </summary>
    internal static bool IsSharePointScope(string? scope)
    {
        if (string.IsNullOrEmpty(scope))
        {
            return false;
        }

        const string sharePointAppId = "00000003-0000-0ff1-ce00-000000000000";
        string appIdScope = scope.StartsWith("api://", StringComparison.OrdinalIgnoreCase) ? scope["api://".Length..] : scope;

        if (appIdScope.StartsWith(sharePointAppId, StringComparison.OrdinalIgnoreCase)
            && (appIdScope.Length == sharePointAppId.Length || appIdScope[sharePointAppId.Length] == '/'))
        {
            return true;
        }

        if (!Uri.TryCreate(scope, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        string host = uri.Host.EndsWith('.') ? uri.Host[..^1] : uri.Host;

        return s_sharePointHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private Task RunCredentialCheckAsync(CancellationToken cancellationToken) => CredentialCheck?.RunOnceAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>
    /// Acquire with the SharePoint options, skipping the cache when it returns a token issued for a client secret.
    /// </summary>
    private async Task<string> AcquireWithSharePointOptionsAsync(string optionsName, string scope, string? tenantId, CancellationToken cancellationToken)
    {
        string token = await AcquireAsync(optionsName, scope, tenantId, forceRefresh: false, cancellationToken).ConfigureAwait(false);

        if (IsIssuedForClientSecret(token))
        {
            // The SharePoint options share the app token cache with the bot's main options, so a secret-issued token
            // cached by GetAppTokenAsync for the same scope and tenant can be returned here. Skipping the cache gets one
            // from the SharePoint options' own credential.
            if (Activity.Current is { OperationName: Telemetry.Spans.AuthOutbound, Kind: ActivityKind.Client } span)
            {
                span.SetTag(Telemetry.Tags.AuthTokenCachedSecretDropped, true);
            }

            token = await AcquireAsync(optionsName, scope, tenantId, forceRefresh: true, cancellationToken).ConfigureAwait(false);

            // SharePoint would reject it with a 401 that doesn't say why, so it isn't sent, and the error says why instead.
            if (IsIssuedForClientSecret(token))
            {
                throw new SharePointClientSecretTokenException();
            }
        }

        return token;
    }

    private async Task<string> AcquireAsync(string optionsName, string scope, string? tenantId, bool forceRefresh, CancellationToken cancellationToken)
    {
        AuthorizationHeaderProviderOptions options = CreateOptions(optionsName, managedIdentityOptions, out _);

        // Left unset rather than defaulted, so a single-tenant app keeps the authority its configuration already
        // resolves. Setting one here would override that, which is only right when the caller knows better.
        if (!string.IsNullOrEmpty(tenantId))
        {
            options.AcquireTokenOptions.Tenant = tenantId;
        }

        options.AcquireTokenOptions.ForceRefresh = forceRefresh;

        return StripScheme(await _authorizationHeaderProvider
            .CreateAuthorizationHeaderForAppAsync(scope, options, cancellationToken)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Count, and warn about once, a token issued for a client secret that <see cref="GetAppTokenAsync"/> returns for a SharePoint scope.
    /// Reads the token it already has, so it adds no request, and never throws.
    /// </summary>
    private void NoteClientSecretTokenForSharePoint(string scope, string? token)
    {
        try
        {
            if (string.IsNullOrEmpty(token) || !IsSharePointScope(scope) || !IsIssuedForClientSecret(token))
            {
                return;
            }

            Telemetry.AppTokenClientSecretSharePoint.Add(1);

            if (Interlocked.Exchange(ref _warnedAppTokenClientSecretSharePoint, 1) == 0)
            {
                Logger.AppTokenIssuedForClientSecretForSharePoint();
            }
        }
#pragma warning disable CA1031 // A log line must never fail the token request.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// Whether the SharePoint options have a credential for file downloads: a managed identity, a certificate or a federated identity credential.
    /// <para>Entries Microsoft.Identity.Web has marked to skip still count. It marks a certificate it could not load, and that has to surface as its load error rather than as "no certificate configured".</para>
    /// </summary>
    private bool HasSharePointCredential(string optionsName)
    {
        CreateOptions(optionsName, managedIdentityOptions, out ManagedIdentityOptions? managedIdentity);

        if (managedIdentity is not null)
        {
            return true;
        }

        MicrosoftIdentityApplicationOptions? options = ApplicationOptions?.Get(optionsName);

        if (options is null)
        {
            return true;
        }

        return !string.IsNullOrEmpty(options.ClientId)
            && (options.ClientCredentials ?? []).Any(credential => credential.CredentialType is CredentialType.Certificate or CredentialType.SignedAssertion);
    }

    /// <summary>Describe the credential the named options use, for a log line.</summary>
    private string Describe(string optionsName)
    {
        CreateOptions(optionsName, managedIdentityOptions, out ManagedIdentityOptions? managedIdentity);

        return CredentialCheck.Describe(OptionsName, ApplicationOptions?.Get(optionsName).ClientCredentials, managedIdentity, CredentialCheck?.Configured ?? [])
            ?? $"the credentials in {OptionsName}:ClientCredentials";
    }

    private void WarnDownloadWithoutSharePointToken(string optionsName, string reason)
    {
        if (Interlocked.Exchange(ref _warnedDownloadWithoutSharePointToken, 1) == 0)
        {
            Logger.DownloadSentWithoutSharePointToken(Describe(optionsName), reason);
        }
    }

    /// <summary>
    /// Why the named options didn't give a token, for a log line. When no credential loads, Microsoft.Identity.Web throws an <see cref="ArgumentException"/>
    /// whose message carries the stack traces, with the load errors as its inner exception, in the order of the list.
    /// </summary>
    private string FailureReason(string optionsName, Exception exception)
    {
        if (exception is ArgumentException { InnerException: null })
        {
            // No entry threw, so this is the certificate the startup check skipped, if any.
            int skippedPosition = 0;

            foreach (CredentialDescription credential in ApplicationOptions?.Get(optionsName).ClientCredentials ?? [])
            {
                string setting = CredentialCheck.SettingFor(OptionsName, credential, skippedPosition++, CredentialCheck?.Configured ?? []);

                if (credential is { Skip: true, CredentialType: CredentialType.Certificate, Certificate: not null } && CredentialCheck.ReasonFor(credential) is { } reason)
                {
                    return $"Couldn't load the certificate from {setting}: {reason}";
                }
            }
        }

        if (exception is not ArgumentException { InnerException: { } inner })
        {
            return MessageOf(exception);
        }

        Exception first = inner is AggregateException { InnerExceptions.Count: > 0 } aggregate ? aggregate.InnerExceptions[0] : inner;
        int position = 0;

        foreach (CredentialDescription credential in ApplicationOptions?.Get(optionsName).ClientCredentials ?? [])
        {
            string setting = CredentialCheck.SettingFor(OptionsName, credential, position++, CredentialCheck?.Configured ?? []);

            if (credential.Skip)
            {
                continue;
            }

            // The first entry Microsoft.Identity.Web tried is the one the first error is for.
            return credential is { CredentialType: CredentialType.Certificate, Certificate: null }
                ? $"Couldn't load the certificate from {setting}: {CredentialCheck.ReasonFor(credential, setting, first)}"
                : MessageOf(first);
        }

        return MessageOf(first);
    }

    /// <summary>
    /// An exception's message for a log line. For an error from Entra, its error code and description, such as
    /// <c>invalid_client: AADSTS700027: ...</c>, without the advice MSAL puts around them.
    /// </summary>
    internal static string MessageOf(Exception exception)
    {
        if (exception is Microsoft.Identity.Client.MsalServiceException { ErrorCode: { Length: > 0 } errorCode, ResponseBody: { Length: > 0 } body })
        {
            try
            {
                using JsonDocument response = JsonDocument.Parse(body);

                if (response.RootElement.ValueKind == JsonValueKind.Object
                    && response.RootElement.TryGetProperty("error_description", out JsonElement description)
                    && description.ValueKind == JsonValueKind.String
                    && description.GetString() is { Length: > 0 } text)
                {
                    return $"{errorCode}: {text}";
                }
            }
            catch (JsonException)
            {
                // Not Entra's JSON, so MSAL's message is all there is.
            }
        }

        return exception.Message;
    }

    /// <summary>
    /// The SDK reads Entra's <c>appidacr</c> (or <c>azpacr</c> in v2 tokens) to tell whether a token was issued for a client secret.
    /// </summary>
    internal static bool IsIssuedForClientSecret(string token)
    {
        try
        {
            JsonWebToken jwt = new(token);

            string? method = jwt.TryGetPayloadValue("appidacr", out string? appidacr) ? appidacr
                : jwt.TryGetPayloadValue("azpacr", out string? azpacr) ? azpacr
                : null;

            return method == "1";
        }
        catch (ArgumentException)
        {
            // Not a JWT, so there is no claim to read.
            return false;
        }
    }

    /// <summary>
    /// Build the acquisition options for a named MSAL configuration, applying user-assigned managed identity when the named entry configures one.
    /// <para>Shared with <see cref="BotAuthenticationHandler"/> so the two acquisition sites cannot drift on which identity they acquire as.</para>
    /// </summary>
    /// <param name="optionsName">The named MSAL configuration to acquire against.</param>
    /// <param name="managedIdentityOptions">Optional managed identity options monitor.</param>
    /// <param name="appliedManagedIdentity">The managed identity that was applied, or <c>null</c> when none was.</param>
    internal static AuthorizationHeaderProviderOptions CreateOptions(
        string optionsName,
        IOptionsMonitor<ManagedIdentityOptions>? managedIdentityOptions,
        out ManagedIdentityOptions? appliedManagedIdentity)
    {
        AuthorizationHeaderProviderOptions options = new()
        {
            AcquireTokenOptions = new AcquireTokenOptions()
            {
                AuthenticationOptionsName = optionsName,
            }
        };

        appliedManagedIdentity = null;

        // Conditionally apply ManagedIdentity configuration if registered
        if (managedIdentityOptions is not null)
        {
            ManagedIdentityOptions miOptions = managedIdentityOptions.Get(optionsName);

            if (!string.IsNullOrEmpty(miOptions.UserAssignedClientId))
            {
                options.AcquireTokenOptions.ManagedIdentity = miOptions;
                appliedManagedIdentity = miOptions;
            }
        }

        return options;
    }

    private static string StripScheme(string header)
        => header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..] : header;
}
