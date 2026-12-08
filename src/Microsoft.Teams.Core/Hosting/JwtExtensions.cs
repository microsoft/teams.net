// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Validators;

namespace Microsoft.Teams.Core.Hosting
{
    /// <summary>
    /// Provides extension methods for configuring JWT authentication and authorization for bots and agents.
    /// </summary>
    public static class JwtExtensions
    {
        /// <summary>
        /// App ID of the Agent 365 platform.
        /// </summary>
        internal const string Agent365PlatformAppId = "5a807f24-c9de-44ee-a3a7-329e88a00ffc";

        /// <summary>
        /// <see cref="HttpContext.Items"/> key set when an Entra token validated, but its caller app is not <see cref="Agent365PlatformAppId"/>.
        /// The value is the caller app ID, or an empty string when the token carries none.
        /// Read by <see cref="BotApplication.ProcessAsync(HttpContext, CancellationToken)"/>.
        /// </summary>
        internal static readonly object EntraCallerAppNotAllowedKey = new();

        /// <summary>
        /// Adds JWT authentication for bots and agents using configuration from appsettings.
        /// </summary>
        /// <param name="services">The service collection to add authentication to.</param>
        /// <param name="aadSectionName">The configuration section name for the settings. Defaults to "AzureAd".</param>
        /// <param name="logger">The logger instance for logging.</param>
        /// <returns>An <see cref="AuthenticationBuilder"/> for further authentication configuration.</returns>
        public static AuthenticationBuilder AddBotAuthentication(this IServiceCollection services, string aadSectionName = BotConfig.DefaultSectionName, ILogger? logger = null)
        {
            BotConfig botConfig = BotConfig.Resolve(services, aadSectionName);
            AuthenticationBuilder builder = services.AddAuthentication();
            builder.AddBotAuthentication(botConfig, logger);
            return builder;
        }

        /// <summary>
        /// Adds JWT authentication for bots and agents with manually provided configuration values.
        /// </summary>
        /// <param name="services">The service collection to add authentication to.</param>
        /// <param name="clientId">The application (client) ID for token validation.</param>
        /// <param name="tenantId">The Azure AD tenant ID. Can be empty for multi-tenant scenarios.</param>
        /// <param name="schemeName">The authentication scheme name. Defaults to "AzureAd".</param>
        /// <param name="logger">Optional logger instance for logging. If null, a NullLogger will be used.</param>
        /// <returns>An <see cref="AuthenticationBuilder"/> for further authentication configuration.</returns>
        public static AuthenticationBuilder AddBotAuthentication(
            this IServiceCollection services,
            string clientId,
            string tenantId = "",
            string schemeName = BotConfig.DefaultSectionName,
            ILogger? logger = null)
        {
            AuthenticationBuilder builder = services.AddAuthentication();
            builder.AddBotAuthentication(clientId, tenantId, schemeName, logger);
            return builder;
        }

        /// <summary>
        /// Adds JWT authentication for bots and agents to an existing authentication builder.
        /// Use this overload when registering multiple authentication schemes to avoid calling AddAuthentication() multiple times.
        /// </summary>
        /// <param name="builder">The existing authentication builder.</param>
        /// <param name="clientId">The application (client) ID for token validation.</param>
        /// <param name="tenantId">The Azure AD tenant ID. Can be empty for multi-tenant scenarios.</param>
        /// <param name="schemeName">The authentication scheme name.</param>
        /// <param name="logger">Optional logger instance for logging. If null, a NullLogger will be used.</param>
        /// <returns>The <see cref="AuthenticationBuilder"/> for chaining.</returns>
        public static AuthenticationBuilder AddBotAuthentication(
            this AuthenticationBuilder builder,
            string clientId,
            string tenantId = "",
            string schemeName = BotConfig.DefaultSectionName,
            ILogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            BotConfig? botConfig = ResolveBotConfig(builder.Services, schemeName);
            if (botConfig?.DangerouslyAllowUnauthenticatedRequests == true)
            {
                builder.AddBypassAuthentication(schemeName, logger);
            }
            else if (string.IsNullOrWhiteSpace(clientId))
            {
                builder.AddAuthenticationNotConfigured(schemeName);
            }
            else
            {
                builder.AddTeamsJwtBearer(schemeName, clientId, tenantId, logger);
            }
            return builder;
        }

        /// <summary>
        /// Adds authorization policies to the service collection using configuration from appsettings.
        /// </summary>
        /// <param name="services">The service collection to add authorization to.</param>
        /// <param name="aadSectionName">The configuration section name for the settings. Defaults to "AzureAd".</param>
        /// <param name="logger">Optional logger instance for logging. If null, a NullLogger will be used.</param>
        /// <returns>An <see cref="AuthorizationBuilder"/> for further authorization configuration.</returns>
        public static AuthorizationBuilder AddBotAuthorization(this IServiceCollection services, string aadSectionName = BotConfig.DefaultSectionName, ILogger? logger = null)
        {
            logger ??= NullLogger.Instance;

            BotConfig botConfig = BotConfig.Resolve(services, aadSectionName);
            return services.AddBotAuthorization(botConfig, logger);
        }

        /// <summary>
        /// Adds authorization policies to the service collection using configuration from appsettings.
        /// </summary>
        /// <param name="services">The service collection to add authorization to.</param>
        /// <param name="botConfig">The bot configuration settings.</param>
        /// <param name="logger">Optional logger instance for logging. If null, a NullLogger will be used.</param>
        /// <returns>An <see cref="AuthorizationBuilder"/> for further authorization configuration.</returns>
        internal static AuthorizationBuilder AddBotAuthorization(this IServiceCollection services, BotConfig botConfig, ILogger? logger = null)
        {
            logger ??= NullLogger.Instance;

            // Call AddTeamsJwtBearer with the already-resolved BotConfig to avoid a redundant
            // BotConfig.Resolve call (and duplicate startup log) that would occur through the
            // public string-based AddBotAuthentication → AddTeamsJwtBearer chain.
            AuthenticationBuilder authBuilder = services.AddAuthentication();
            authBuilder.AddBotAuthentication(botConfig, logger);

            return services
                .AddAuthorizationBuilder()
                .AddDefaultPolicy(botConfig.SectionName, policy =>
                {
                    policy.AuthenticationSchemes.Add(botConfig.SectionName);
                    policy.RequireAuthenticatedUser();
                });
        }

        /// <summary>
        /// Adds authorization policies to the service collection with manually provided configuration values.
        /// </summary>
        /// <param name="services">The service collection to add authorization to.</param>
        /// <param name="clientId">The application (client) ID for token validation.</param>
        /// <param name="tenantId">The Azure AD tenant ID. Can be empty for multi-tenant scenarios.</param>
        /// <param name="schemeName">The authentication scheme name. Defaults to "AzureAd".</param>
        /// <param name="logger">Optional logger instance for logging. If null, a NullLogger will be used.</param>
        /// <returns>An <see cref="AuthorizationBuilder"/> for further authorization configuration.</returns>
        public static AuthorizationBuilder AddBotAuthorization(
            this IServiceCollection services,
            string clientId,
            string tenantId = "",
            string schemeName = BotConfig.DefaultSectionName,
            ILogger? logger = null)
        {
            services.AddBotAuthentication(clientId, tenantId, schemeName, logger);

            return services
                .AddAuthorizationBuilder()
                .AddDefaultPolicy(schemeName, policy =>
                {
                    policy.AuthenticationSchemes.Add(schemeName);
                    policy.RequireAuthenticatedUser();
                });
        }

        internal static string ValidateTeamsIssuer(string issuer, SecurityToken token, string configuredTenantId, string entraInstance, string botTokenIssuer)
        {
            // Bot Framework tokens. The expected issuer varies by sovereign cloud
            // (e.g. https://api.botframework.us for USGov) so it comes from configuration.
            if (issuer.Equals(botTokenIssuer, StringComparison.OrdinalIgnoreCase))
            {
                return issuer;
            }

            // Entra tokens - bot-to-bot (agent) and user (tab/API)
            // Use the token's own tid claim for multi-tenant; fall back to configured tenant.
            // The v2.0 expected issuer is derived from the configured Entra instance so sovereign
            // tokens (e.g. login.microsoftonline.us) validate correctly.
            (_, string? tid) = GetTokenClaims(token);
            string? effectiveTenant = string.IsNullOrEmpty(configuredTenantId) ? tid : configuredTenantId;

            if (effectiveTenant is not null &&
                (issuer == $"{entraInstance}{effectiveTenant}/v2.0" ||
                 issuer == $"https://sts.windows.net/{effectiveTenant}/"))
            {
                return issuer;
            }

            throw new SecurityTokenInvalidIssuerException(
                $"Issuer '{issuer}' is not valid for tenant '{effectiveTenant ?? "<unknown>"}'.");
        }

        /// <summary>
        /// Picks the OIDC metadata authority to fetch signing keys from based on the token's
        /// issuer claim. Tokens issued by the configured Bot Framework issuer (e.g. the public
        /// "https://api.botframework.com" or a sovereign equivalent like "https://api.botframework.us")
        /// resolve to the configured Bot OIDC URL; all others fall through to the Entra tenant authority.
        /// Returns <see cref="string.Empty"/> when no keys should be fetched: the issuer is missing, or the
        /// token's <c>tid</c> is not a tenant GUID whose issuer exactly matches the token's issuer.
        /// </summary>
        internal static string ResolveSigningAuthority(string? iss, string? tid, string botTokenIssuer, string botOidcUrl, string entraInstance)
        {
            if (iss is null) return string.Empty;
            if (iss.Equals(botTokenIssuer, StringComparison.OrdinalIgnoreCase)) return botOidcUrl;

            // tid is unverified here and selects the signing keys, so it must not be able to alter the metadata URL.
            if (tid is not null && !IsEntraIssuerForTenant(iss, tid, entraInstance)) return string.Empty;

            return $"{entraInstance}{Uri.EscapeDataString(tid ?? "botframework.com")}/v2.0/.well-known/openid-configuration";
        }

        private static bool IsEntraIssuerForTenant(string iss, string tid, string entraInstance) =>
            // Guid parsing tolerates whitespace and "+"/"0x" in segments, so require the tid to round-trip exactly.
            Guid.TryParseExact(tid, "D", out Guid parsed) &&
            string.Equals(parsed.ToString("D"), tid, StringComparison.OrdinalIgnoreCase) &&
            (iss == $"{entraInstance}{tid}/v2.0" || iss == $"https://sts.windows.net/{tid}/");

        /// <summary>
        /// Returns the client app that requested an Entra token when it is not <see cref="Agent365PlatformAppId"/>, or <see langword="null"/> when it is allowed or the token is a Bot Framework token.
        /// Entra v2 tokens carry the caller in <c>azp</c> and v1 tokens carry it in <c>appid</c>.
        /// <c>appid</c> is only consulted when <c>azp</c> is absent, so a present but invalid <c>azp</c> is rejected.
        /// </summary>
        internal static string? GetDisallowedEntraCallerApp(JsonWebToken token, string botTokenIssuer)
        {
            if (token.Issuer.Equals(botTokenIssuer, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return EvaluateCallerApp(ResolveCallerAppId(token));
        }

        /// <summary>
        /// Returns the client app that requested an Entra token when it is not <see cref="Agent365PlatformAppId"/>, or <see langword="null"/> when it is allowed or the token is a Bot Framework token.
        /// Reads the issuer and caller app from a <see cref="ClaimsIdentity"/> for inbound paths that validate the token outside this package.
        /// Entra v2 tokens carry the caller in <c>azp</c> and v1 tokens carry it in <c>appid</c>.
        /// <c>appid</c> is only consulted when <c>azp</c> is absent, so a present but invalid <c>azp</c> is rejected.
        /// </summary>
        internal static string? GetDisallowedEntraCallerApp(ClaimsIdentity identity, string botTokenIssuer)
        {
            // An unauthenticated identity carries no validated caller app to enforce, which is the shape the Agents SDK produces when bot authentication is not configured, so there is nothing to gate.
            if (!identity.IsAuthenticated)
            {
                return null;
            }

            string? issuer = identity.FindFirst("iss")?.Value;
            if (issuer is not null && issuer.Equals(botTokenIssuer, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return EvaluateCallerApp(ResolveCallerAppId(identity));
        }

        private static string? ResolveCallerAppId(JsonWebToken token)
        {
            // The token reader requires azp to be a single string and rejects an array-valued or otherwise non-string azp while parsing, so azp is read directly as a string here.
            // appid is only consulted when azp is absent, so a present but invalid azp is rejected rather than falling back.
            return token.TryGetPayloadValue("azp", out string? azp)
                ? azp
                : token.TryGetPayloadValue("appid", out string? appid) ? appid : null;
        }

        private static string? ResolveCallerAppId(ClaimsIdentity identity)
        {
            // A ClaimsIdentity flattens an array-valued azp into multiple claims, so more than one azp is treated as non-string and rejected.
            List<Claim> azpClaims = identity.FindAll("azp").ToList();
            if (azpClaims.Count > 0)
            {
                return azpClaims.Count == 1 ? azpClaims[0].Value : string.Empty;
            }

            return identity.FindFirst("appid")?.Value;
        }

        private static string? EvaluateCallerApp(string? callerAppId) =>
            string.Equals(callerAppId, Agent365PlatformAppId, StringComparison.OrdinalIgnoreCase)
                ? null
                : callerAppId ?? string.Empty;

        private static (string? iss, string? tid) GetTokenClaims(SecurityToken token) =>
            token is JsonWebToken jwt
                ? (jwt.Issuer, jwt.TryGetClaim("tid", out Claim? c) ? c.Value : null)
                : (null, null);

        /// <summary>
        /// Overload that accepts an already-resolved <see cref="BotConfig"/> to avoid a redundant
        /// BotConfig resolution call during internal registration paths.
        /// </summary>
        private static AuthenticationBuilder AddTeamsJwtBearer(this AuthenticationBuilder builder, BotConfig botConfig, ILogger? logger = null)
        {
            return builder.AddTeamsJwtBearer(
                botConfig.SectionName,
                botConfig.ClientId,
                botConfig.TenantId,
                botConfig.OpenIdMetadataUrl,
                botConfig.EntraInstance,
                botConfig.BotTokenIssuer,
                logger);
        }

        private static AuthenticationBuilder AddBotAuthentication(this AuthenticationBuilder builder, BotConfig botConfig, ILogger? logger = null)
        {
            if (botConfig.DangerouslyAllowUnauthenticatedRequests)
            {
                builder.AddBypassAuthentication(botConfig.SectionName, logger);
            }
            else if (string.IsNullOrWhiteSpace(botConfig.ClientId))
            {
                builder.AddAuthenticationNotConfiguredScheme(botConfig.SectionName);
            }
            else
            {
                builder.AddTeamsJwtBearer(botConfig, logger);
            }

            return builder;
        }

        private static BotConfig? ResolveBotConfig(IServiceCollection services, string sectionName)
        {
            return services.Any(d => d.ServiceType == typeof(IConfiguration))
                ? BotConfig.Resolve(services, sectionName, log: false)
                : null;
        }

        private static AuthenticationBuilder AddAuthenticationNotConfigured(this AuthenticationBuilder builder, string schemeName)
        {
            AddBotApplicationExtensions.LogFromServices(builder.Services, l => l.AuthenticationNotConfigured(schemeName));
            return builder.AddAuthenticationNotConfiguredScheme(schemeName);
        }

        private static AuthenticationBuilder AddAuthenticationNotConfiguredScheme(this AuthenticationBuilder builder, string schemeName)
        {
            builder.AddScheme<AuthenticationSchemeOptions, AuthenticationNotConfiguredHandler>(schemeName, _ => { });
            return builder;
        }

        private static AuthenticationBuilder AddTeamsJwtBearer(this AuthenticationBuilder builder, string schemeName, string audience, string tenantId, ILogger? logger = null)
        {
            // Resolve sovereign-cloud-aware URLs from the same AzureAd section that produced clientId/tenantId.
            // Defaults to the public-cloud values when IConfiguration is not registered (manual-credentials callers)
            // or when the section is missing or doesn't override them.
            string botOidcUrl = BotConfig.DefaultOpenIdMetadataUrl;
            string entraInstance = BotConfig.DefaultEntraInstance;
            string botTokenIssuer = BotConfig.DefaultBotTokenIssuer;
            BotConfig? botConfig = ResolveBotConfig(builder.Services, schemeName);
            if (botConfig is not null)
            {
                botOidcUrl = botConfig.OpenIdMetadataUrl;
                entraInstance = botConfig.EntraInstance;
                botTokenIssuer = botConfig.BotTokenIssuer;
            }

            return builder.AddTeamsJwtBearer(schemeName, audience, tenantId, botOidcUrl, entraInstance, botTokenIssuer, logger);
        }

        private static AuthenticationBuilder AddTeamsJwtBearer(
            this AuthenticationBuilder builder,
            string schemeName,
            string audience,
            string tenantId,
            string botOidcUrl,
            string entraInstance,
            string botTokenIssuer,
            ILogger? logger)
        {

            // One ConfigurationManager per OIDC authority, shared safely across all requests.
            ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> configManagerCache = new(StringComparer.OrdinalIgnoreCase);

            // Cache resolved configurations to avoid blocking async calls on every token validation.
            // ConfigurationManager handles background refresh internally; we cache the Task so that
            // only the first call per authority actually blocks.
            ConcurrentDictionary<string, Task<OpenIdConnectConfiguration>> configCache = new(StringComparer.OrdinalIgnoreCase);

            builder.AddJwtBearer(schemeName, jwtOptions =>
            {
                jwtOptions.SaveToken = true;
                jwtOptions.IncludeErrorDetails = true;
                jwtOptions.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidAudiences = [audience, $"api://{audience}", $"api://botid-{audience}"],
                    IssuerValidator = (issuer, token, _) => ValidateTeamsIssuer(issuer, token, tenantId, entraInstance, botTokenIssuer),
                    IssuerSigningKeyResolver = (_, securityToken, _, _) =>
                    {
                        (string? iss, string? tid) = GetTokenClaims(securityToken);
                        if (iss is null) return [];

                        string authority = ResolveSigningAuthority(iss, tid, botTokenIssuer, botOidcUrl, entraInstance);
                        if (authority.Length == 0) return [];

                        logger?.ResolvingSigningKeys(authority, iss);

                        ConfigurationManager<OpenIdConnectConfiguration> manager = configManagerCache.GetOrAdd(authority, a =>
                            new ConfigurationManager<OpenIdConnectConfiguration>(
                                a,
                                new OpenIdConnectConfigurationRetriever(),
                                new HttpDocumentRetriever { RequireHttps = jwtOptions.RequireHttpsMetadata }));

                        // Cache the Task so only the first call per authority blocks;
                        // subsequent calls return the already-completed task synchronously.
                        // ConfigurationManager handles background refresh of stale configs internally.
                        Task<OpenIdConnectConfiguration> configTask = configCache.GetOrAdd(authority,
                            _ => manager.GetConfigurationAsync(CancellationToken.None));

                        OpenIdConnectConfiguration config = configTask.ConfigureAwait(false).GetAwaiter().GetResult();
                        return config.SigningKeys;
                    }
                };
                jwtOptions.TokenValidationParameters.EnableAadSigningKeyIssuerValidation();
                jwtOptions.MapInboundClaims = true;
                jwtOptions.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        ILogger log = GetLogger(context.HttpContext, logger);
                        log.TokenValidated(schemeName);
                        if (context.SecurityToken is JsonWebToken jwt)
                        {
                            if (log.IsEnabled(LogLevel.Trace))
                            {
                                string claims = Environment.NewLine + string.Join(Environment.NewLine, jwt.Claims.Select(c => $"  {c.Type}: {c.Value}"));
                                log.IncomingTokenClaims(claims);
                            }

                            string? disallowedCallerApp = GetDisallowedEntraCallerApp(jwt, botTokenIssuer);
                            if (disallowedCallerApp is not null)
                            {
                                context.HttpContext.Items[EntraCallerAppNotAllowedKey] = disallowedCallerApp;
                            }
                        }
                        return Task.CompletedTask;
                    },
                    OnForbidden = context =>
                    {
                        GetLogger(context.HttpContext, logger).ForbiddenForScheme(schemeName);
                        return Task.CompletedTask;
                    },
                    OnAuthenticationFailed = context =>
                    {
                        ILogger log = GetLogger(context.HttpContext, logger);

                        string? tokenIssuer = null;
                        string? tokenAudience = null;
                        string? tokenExpiration = null;
                        string? tokenSubject = null;
                        string authHeader = context.Request.Headers.Authorization.ToString();
                        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                JsonWebToken jwt = new(authHeader["Bearer ".Length..].Trim());
                                (tokenIssuer, _) = GetTokenClaims(jwt);
                                tokenAudience = jwt.GetClaim("aud")?.Value;
                                tokenExpiration = jwt.ValidTo.ToString("o");
                                tokenSubject = jwt.Subject;
                            }
                            catch (ArgumentException) { }
                        }

                        TokenValidationParameters? validationParams = context.Options?.TokenValidationParameters;
                        string expectedAudiences = validationParams?.ValidAudiences is not null
                            ? string.Join(", ", validationParams.ValidAudiences)
                            : validationParams?.ValidAudience ?? "n/a";
                        log.JwtAuthenticationFailed(
                            context.Exception,
                            schemeName,
                            context.Exception.Message,
                            tokenIssuer ?? "n/a",
                            tokenAudience ?? "n/a",
                            tokenExpiration ?? "n/a",
                            tokenSubject ?? "n/a",
                            expectedAudiences);

                        return Task.CompletedTask;
                    }
                };
                jwtOptions.Validate();
            });
            return builder;
        }

        private static AuthenticationBuilder AddBypassAuthentication(this AuthenticationBuilder builder, string schemeName, ILogger? logger = null)
        {
            (logger ?? NullLogger.Instance).BypassAuthenticationConfigured(schemeName);

            builder.AddJwtBearer(schemeName, jwtOptions =>
            {
#pragma warning disable CA5404 // Do not disable token validation checks
                jwtOptions.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false,
                    ValidateIssuerSigningKey = false,
                    RequireSignedTokens = false,
                    SignatureValidator = (token, _) => new JsonWebToken(token)
                };
#pragma warning restore CA5404 // Do not disable token validation checks
                jwtOptions.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        // Always succeed authentication even without a token
                        GetLogger(context.HttpContext, logger).BypassAuthenticationSucceeded(schemeName);
                        context.NoResult();
                        context.Principal = new System.Security.Claims.ClaimsPrincipal(
                            new System.Security.Claims.ClaimsIdentity("BypassAuth"));
                        context.Success();
                        return Task.CompletedTask;
                    }
                };
            });
            return builder;
        }

        private static ILogger GetLogger(HttpContext context, ILogger? fallback) =>
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(JwtExtensions).FullName ?? "JwtExtensions")
            ?? fallback
            ?? NullLogger.Instance;
    }
}
