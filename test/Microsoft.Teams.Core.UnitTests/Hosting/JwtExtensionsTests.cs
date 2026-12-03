// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Teams.Core.Hosting;
using Moq;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public class JwtExtensionsTests
{
    private const string Tenant = "00000000-0000-0000-0000-000000000001";
    private const string ClientId = "11111111-1111-1111-1111-111111111111";

    private static SecurityToken FakeJsonWebToken(string tenantId)
    {
        // Minimal JWT-shaped string with a tid claim for token-claim extraction.
        JsonWebTokenHandler handler = new();
        SecurityTokenDescriptor descriptor = new()
        {
            Issuer = "unused-by-test",
            Claims = new Dictionary<string, object> { ["tid"] = tenantId },
        };
        return new JsonWebToken(handler.CreateToken(descriptor));
    }

    [Fact]
    public void ValidateTeamsIssuer_AcceptsBotFrameworkIssuer()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);

        string result = JwtExtensions.ValidateTeamsIssuer(
            "https://api.botframework.com", token, Tenant, "https://login.microsoftonline.com/", "https://api.botframework.com");

        Assert.Equal("https://api.botframework.com", result);
    }

    [Theory]
    [InlineData("https://api.botframework.us")]
    [InlineData("https://api.botframework.azure.cn")]
    public void ValidateTeamsIssuer_AcceptsSovereignBotFrameworkIssuer_WhenConfigured(string sovereignBotIssuer)
    {
        SecurityToken token = FakeJsonWebToken(Tenant);

        string result = JwtExtensions.ValidateTeamsIssuer(
            sovereignBotIssuer, token, Tenant, "https://login.microsoftonline.us/", sovereignBotIssuer);

        Assert.Equal(sovereignBotIssuer, result);
    }

    [Fact]
    public void ValidateTeamsIssuer_RejectsPublicBotIssuer_WhenSovereignBotIssuerConfigured()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);

        Assert.Throws<SecurityTokenInvalidIssuerException>(() =>
            JwtExtensions.ValidateTeamsIssuer(
                "https://api.botframework.com", token, Tenant,
                "https://login.microsoftonline.us/", "https://api.botframework.us"));
    }

    [Fact]
    public void ValidateTeamsIssuer_AcceptsPublicEntraV2Issuer()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);
        string issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";

        string result = JwtExtensions.ValidateTeamsIssuer(
            issuer, token, Tenant, "https://login.microsoftonline.com/", "https://api.botframework.com");

        Assert.Equal(issuer, result);
    }

    [Fact]
    public void ValidateTeamsIssuer_AcceptsSovereignEntraIssuer_WhenInstanceConfigured()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);
        string sovereignInstance = "https://login.microsoftonline.us/";
        string issuer = $"{sovereignInstance}{Tenant}/v2.0";

        string result = JwtExtensions.ValidateTeamsIssuer(
            issuer, token, Tenant, sovereignInstance, "https://api.botframework.com");

        Assert.Equal(issuer, result);
    }

    [Fact]
    public void ValidateTeamsIssuer_RejectsPublicEntraIssuer_WhenSovereignInstanceConfigured()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);
        string publicIssuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";

        SecurityTokenInvalidIssuerException ex = Assert.Throws<SecurityTokenInvalidIssuerException>(() =>
            JwtExtensions.ValidateTeamsIssuer(
                publicIssuer, token, Tenant, "https://login.microsoftonline.us/", "https://api.botframework.com"));

        Assert.Contains(publicIssuer, ex.Message, StringComparison.Ordinal);
        Assert.Contains(Tenant, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateTeamsIssuer_AcceptsStsWindowsNetV1Issuer()
    {
        SecurityToken token = FakeJsonWebToken(Tenant);
        string issuer = $"https://sts.windows.net/{Tenant}/";

        string result = JwtExtensions.ValidateTeamsIssuer(
            issuer, token, Tenant, "https://login.microsoftonline.com/", "https://api.botframework.com");

        Assert.Equal(issuer, result);
    }

    [Fact]
    public void ResolveSigningAuthority_RoutesPublicBotIssuer_ToConfiguredBotOidcUrl()
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: "https://api.botframework.com",
            tid: Tenant,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal("https://login.botframework.com/v1/.well-known/openid-configuration", authority);
    }

    [Theory]
    [InlineData("https://api.botframework.us", "https://login.botframework.azure.us/v1/.well-known/openid-configuration")]
    [InlineData("https://api.botframework.azure.cn", "https://login.botframework.azure.cn/v1/.well-known/openid-configuration")]
    public void ResolveSigningAuthority_RoutesSovereignBotIssuer_ToConfiguredBotOidcUrl(string sovereignBotIssuer, string sovereignBotOidcUrl)
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: sovereignBotIssuer,
            tid: Tenant,
            botTokenIssuer: sovereignBotIssuer,
            botOidcUrl: sovereignBotOidcUrl,
            entraInstance: "https://login.microsoftonline.us/");

        Assert.Equal(sovereignBotOidcUrl, authority);
    }

    [Fact]
    public void ResolveSigningAuthority_RoutesEntraIssuer_ToInstanceDerivedAuthority()
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: $"https://login.microsoftonline.com/{Tenant}/v2.0",
            tid: Tenant,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/v2.0/.well-known/openid-configuration", authority);
    }

    [Fact]
    public void ResolveSigningAuthority_RoutesEntraIssuer_ToSovereignInstanceWhenConfigured()
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: $"https://login.microsoftonline.us/{Tenant}/v2.0",
            tid: Tenant,
            botTokenIssuer: "https://api.botframework.us",
            botOidcUrl: "https://login.botframework.azure.us/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.us/");

        Assert.Equal($"https://login.microsoftonline.us/{Tenant}/v2.0/.well-known/openid-configuration", authority);
    }

    [Fact]
    public void ResolveSigningAuthority_ReturnsEmpty_WhenIssuerNull()
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: null,
            tid: Tenant,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal(string.Empty, authority);
    }

    [Fact]
    public void AddBotAuthentication_ManualOverload_DoesNotThrow_WhenNoIConfigurationRegistered()
    {
        // Regression: AddBotAuthentication(clientId, tenantId) manual overload should remain usable
        // even when no IConfiguration is registered (e.g. plain ServiceCollection scenarios).
        ServiceCollection services = new();
        services.AddLogging();

        Exception? caught = Record.Exception(() => services.AddBotAuthentication(ClientId, Tenant));

        Assert.Null(caught);
    }

    [Fact]
    public async Task AddBotAuthentication_ManualOverload_DangerouslyAllowUnauthenticatedRequests_AuthenticatesWithoutAuthorizationHeader()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAd:ClientId"] = ClientId,
                ["AzureAd:TenantId"] = Tenant,
                ["AzureAd:DangerouslyAllowUnauthenticatedRequests"] = "true",
            })
            .Build();

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddBotAuthentication(ClientId, Tenant);

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        DefaultHttpContext httpContext = new()
        {
            RequestServices = serviceProvider
        };

        AuthenticateResult result = await httpContext.AuthenticateAsync("AzureAd");

        Assert.True(result.Succeeded);
        Assert.Equal("BypassAuth", result.Principal?.Identity?.AuthenticationType);
    }

    [Fact]
    public async Task AddBotAuthorization_DangerouslyAllowUnauthenticatedRequests_AuthenticatesWithoutAuthorizationHeader()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAd:ClientId"] = ClientId,
                ["AzureAd:TenantId"] = Tenant,
                ["AzureAd:DangerouslyAllowUnauthenticatedRequests"] = "true",
            })
            .Build();

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddBotAuthorization();

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        DefaultHttpContext httpContext = new()
        {
            RequestServices = serviceProvider
        };

        AuthenticateResult result = await httpContext.AuthenticateAsync("AzureAd");

        Assert.True(result.Succeeded);
        Assert.Equal("BypassAuth", result.Principal?.Identity?.AuthenticationType);
    }

    [Fact]
    public async Task AddBotAuthorization_NoClientId_ChallengesWithAuthenticationNotConfigured()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAd:TenantId"] = Tenant,
            })
            .Build();

        ServiceCollection services = new();
        ListLoggerProvider loggerProvider = new();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(builder => builder.AddProvider(loggerProvider));
        services.AddBotAuthorization();
        Assert.Contains(
            "Authentication is not configured for scheme 'AzureAd'. Configure ClientId or enable DangerouslyAllowUnauthenticatedRequests for local development.",
            loggerProvider.Messages);

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        await using MemoryStream responseBody = new();
        DefaultHttpContext httpContext = new()
        {
            RequestServices = serviceProvider
        };
        httpContext.Response.Body = responseBody;

        AuthenticateResult result = await httpContext.AuthenticateAsync("AzureAd");
        await httpContext.ChallengeAsync("AzureAd");

        responseBody.Position = 0;
        string body = await new StreamReader(responseBody).ReadToEndAsync();
        Assert.False(result.Succeeded);
        Assert.Equal(StatusCodes.Status401Unauthorized, httpContext.Response.StatusCode);
        Assert.Equal("application/problem+json", httpContext.Response.ContentType);

        using JsonDocument problem = JsonDocument.Parse(body);
        Assert.Equal("Authentication not configured", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(StatusCodes.Status401Unauthorized, problem.RootElement.GetProperty("status").GetInt32());
        Assert.False(problem.RootElement.TryGetProperty("detail", out _));
        Assert.Contains(
            "Authentication is not configured for scheme 'AzureAd'. Configure ClientId or enable DangerouslyAllowUnauthenticatedRequests for local development.",
            loggerProvider.Messages);
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ListLogger(Messages);

        public void Dispose()
        {
        }
    }

    private sealed class ListLogger(List<string> messages) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                messages.Add(formatter(state, exception));
            }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }

    [Fact]
    public void AddBotAuthentication_ConfiguresExpectedInboundAudiences()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBotAuthentication(ClientId, Tenant);

        using ServiceProvider provider = services.BuildServiceProvider();
        JwtBearerOptions options = provider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(BotConfig.DefaultSectionName);

        Assert.Equal(
            [ClientId, $"api://{ClientId}", $"api://botid-{ClientId}"],
            options.TokenValidationParameters.ValidAudiences);
    }

    private const string OtherAppId = "22222222-2222-2222-2222-222222222222";
    private const string EntraIssuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";

    private static async Task<HttpContext> RunOnTokenValidatedAsync(string issuer, Dictionary<string, object> claims)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBotAuthentication(ClientId, Tenant);
        ServiceProvider provider = services.BuildServiceProvider();
        JwtBearerOptions options = provider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(BotConfig.DefaultSectionName);

        JsonWebTokenHandler handler = new();
        SecurityTokenDescriptor descriptor = new() { Issuer = issuer, Claims = claims };
        DefaultHttpContext httpContext = new() { RequestServices = provider };
        TokenValidatedContext context = new(
            httpContext,
            new AuthenticationScheme(BotConfig.DefaultSectionName, null, typeof(JwtBearerHandler)),
            options)
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity()),
            SecurityToken = new JsonWebToken(handler.CreateToken(descriptor)),
        };

        await options.Events.OnTokenValidated(context);
        Assert.Null(context.Result);
        return httpContext;
    }

    [Fact]
    public async Task OnTokenValidated_EntraCallerAppInAzp_IsAllowed()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(EntraIssuer, new() { ["azp"] = JwtExtensions.Agent365PlatformAppId });

        Assert.False(httpContext.Items.ContainsKey(JwtExtensions.EntraCallerAppNotAllowedKey));
    }

    [Fact]
    public async Task OnTokenValidated_EntraCallerAppInAppIdWithoutAzp_IsAllowed()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(
            $"https://sts.windows.net/{Tenant}/",
            new() { ["appid"] = JwtExtensions.Agent365PlatformAppId.ToUpperInvariant() });

        Assert.False(httpContext.Items.ContainsKey(JwtExtensions.EntraCallerAppNotAllowedKey));
    }

    [Fact]
    public async Task OnTokenValidated_EntraOtherCallerAppInAzp_IsMarkedNotAllowed()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(EntraIssuer, new() { ["azp"] = OtherAppId });

        Assert.Equal(OtherAppId, httpContext.Items[JwtExtensions.EntraCallerAppNotAllowedKey]);
    }

    [Fact]
    public async Task OnTokenValidated_EntraOtherCallerAppInAppId_IsMarkedNotAllowed()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(EntraIssuer, new() { ["appid"] = OtherAppId });

        Assert.Equal(OtherAppId, httpContext.Items[JwtExtensions.EntraCallerAppNotAllowedKey]);
    }

    [Fact]
    public async Task OnTokenValidated_EntraWithoutCallerAppClaims_IsMarkedNotAllowed()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(EntraIssuer, new() { ["tid"] = Tenant });

        Assert.Equal(string.Empty, httpContext.Items[JwtExtensions.EntraCallerAppNotAllowedKey]);
    }

    [Fact]
    public async Task OnTokenValidated_EntraAzpTakesPrecedenceOverAppId()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(
            EntraIssuer,
            new() { ["azp"] = OtherAppId, ["appid"] = JwtExtensions.Agent365PlatformAppId });

        Assert.Equal(OtherAppId, httpContext.Items[JwtExtensions.EntraCallerAppNotAllowedKey]);
    }

    [Fact]
    public async Task OnTokenValidated_EntraEmptyAzp_DoesNotFallBackToAppId()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync(
            EntraIssuer,
            new() { ["azp"] = string.Empty, ["appid"] = JwtExtensions.Agent365PlatformAppId });

        Assert.Equal(string.Empty, httpContext.Items[JwtExtensions.EntraCallerAppNotAllowedKey]);
    }

    [Fact]
    public async Task OnTokenValidated_BotFrameworkToken_IsNotCheckedForCallerApp()
    {
        HttpContext httpContext = await RunOnTokenValidatedAsync("https://api.botframework.com", new() { ["appid"] = OtherAppId });

        Assert.False(httpContext.Items.ContainsKey(JwtExtensions.EntraCallerAppNotAllowedKey));
    }

    [Fact]
    public void GetDisallowedEntraCallerApp_ClaimsIdentity_Agent365InAzp_IsAllowed()
    {
        ClaimsIdentity identity = new([new Claim("iss", EntraIssuer), new Claim("azp", JwtExtensions.Agent365PlatformAppId)], "TestAuth");

        Assert.Null(JwtExtensions.GetDisallowedEntraCallerApp(identity, "https://api.botframework.com"));
    }

    [Fact]
    public void GetDisallowedEntraCallerApp_ClaimsIdentity_Agent365InAppIdWithoutAzp_IsAllowed()
    {
        ClaimsIdentity identity = new([new Claim("iss", EntraIssuer), new Claim("appid", JwtExtensions.Agent365PlatformAppId.ToUpperInvariant())], "TestAuth");

        Assert.Null(JwtExtensions.GetDisallowedEntraCallerApp(identity, "https://api.botframework.com"));
    }

    [Fact]
    public void GetDisallowedEntraCallerApp_ClaimsIdentity_OtherAppInAzp_IsDisallowed()
    {
        ClaimsIdentity identity = new([new Claim("iss", EntraIssuer), new Claim("azp", OtherAppId)], "TestAuth");

        Assert.Equal(OtherAppId, JwtExtensions.GetDisallowedEntraCallerApp(identity, "https://api.botframework.com"));
    }

    [Fact]
    public void GetDisallowedEntraCallerApp_ClaimsIdentity_MultipleAzpClaims_IsDisallowed()
    {
        // A ClaimsIdentity flattens an array-valued azp into multiple claims, so more than one azp is not a single string and is rejected rather than falling back to appid.
        ClaimsIdentity identity = new(
        [
            new Claim("iss", EntraIssuer),
            new Claim("azp", JwtExtensions.Agent365PlatformAppId),
            new Claim("azp", OtherAppId),
            new Claim("appid", JwtExtensions.Agent365PlatformAppId),
        ], "TestAuth");

        Assert.Equal(string.Empty, JwtExtensions.GetDisallowedEntraCallerApp(identity, "https://api.botframework.com"));
    }

    [Fact]
    public void GetDisallowedEntraCallerApp_ClaimsIdentity_BotFrameworkIssuer_IsNotChecked()
    {
        ClaimsIdentity identity = new([new Claim("iss", "https://api.botframework.com"), new Claim("azp", OtherAppId)], "TestAuth");

        Assert.Null(JwtExtensions.GetDisallowedEntraCallerApp(identity, "https://api.botframework.com"));
    }

    [Fact]
    public void Agent365PlatformAppId_HasExpectedValue()
    {
        Assert.Equal("5a807f24-c9de-44ee-a3a7-329e88a00ffc", JwtExtensions.Agent365PlatformAppId);
    }

    [Fact]
    public async Task SigningKeyResolver_ReturnsKeyPublishedAfterTheFirstLoad()
    {
        BotFrameworkKeyEndpoint keyEndpoint = new();
        keyEndpoint.Publish("key-1");
        using ServiceProvider provider = BuildBotWithKeyEndpoint(keyEndpoint);
        IssuerSigningKeyResolver resolver = GetSigningKeyResolver(provider);
        Assert.Contains(ResolveBotFrameworkKeys(resolver, "key-1"), key => key.KeyId == "key-1");

        keyEndpoint.Publish("key-2");

        IEnumerable<SecurityKey> keys = await ResolveUntilKeyIsFoundAsync(resolver, "key-2");
        Assert.Contains(keys, key => key.KeyId == "key-2");
        Assert.Equal(2, keyEndpoint.KeyRequestCount);
    }

    [Fact]
    public void SigningKeyResolver_RecoversAfterAFailedFirstLoad()
    {
        BotFrameworkKeyEndpoint keyEndpoint = new();
        keyEndpoint.Publish("key-1");
        keyEndpoint.FailNextRequests = 1;
        using ServiceProvider provider = BuildBotWithKeyEndpoint(keyEndpoint);
        IssuerSigningKeyResolver resolver = GetSigningKeyResolver(provider);
        Assert.ThrowsAny<InvalidOperationException>(() => ResolveBotFrameworkKeys(resolver, "key-1"));

        IEnumerable<SecurityKey> keys = ResolveBotFrameworkKeys(resolver, "key-1");

        Assert.Contains(keys, key => key.KeyId == "key-1");
    }

    [Fact]
    public void ResolveSigningKeys_RequestsRefresh_WhenTheKeyIsUnknown()
    {
        Mock<IConfigurationManager<OpenIdConnectConfiguration>> manager = CreateConfigurationManager("key-1");

        ICollection<SecurityKey> keys = JwtExtensions.ResolveSigningKeys(manager.Object, "key-2");

        Assert.Contains(keys, key => key.KeyId == "key-1");
        manager.Verify(m => m.RequestRefresh(), Times.Once);
    }

    [Theory]
    [InlineData("key-1")]
    [InlineData("")]
    [InlineData(null)]
    public void ResolveSigningKeys_DoesNotRequestRefresh_WhenTheKeyIsKnownOrMissing(string? kid)
    {
        Mock<IConfigurationManager<OpenIdConnectConfiguration>> manager = CreateConfigurationManager("key-1");

        ICollection<SecurityKey> keys = JwtExtensions.ResolveSigningKeys(manager.Object, kid);

        Assert.Contains(keys, key => key.KeyId == "key-1");
        manager.Verify(m => m.RequestRefresh(), Times.Never);
    }

    private const string BotFrameworkIssuer = "https://api.botframework.com";

    private static Mock<IConfigurationManager<OpenIdConnectConfiguration>> CreateConfigurationManager(string keyId)
    {
        OpenIdConnectConfiguration config = new();
        config.SigningKeys.Add(CreateRsaKey(keyId));
        Mock<IConfigurationManager<OpenIdConnectConfiguration>> manager = new();
        manager.Setup(m => m.GetConfigurationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(config);
        return manager;
    }

    private static RsaSecurityKey CreateRsaKey(string keyId) => new(RSA.Create(2048)) { KeyId = keyId };

    private static ServiceProvider BuildBotWithKeyEndpoint(BotFrameworkKeyEndpoint keyEndpoint)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBotAuthentication(ClientId, Tenant);
        // Sends the metadata and key requests to the in-memory endpoint instead of login.botframework.com.
        services.PostConfigure<JwtBearerOptions>(BotConfig.DefaultSectionName, options => options.Backchannel = new HttpClient(keyEndpoint));
        return services.BuildServiceProvider();
    }

    private static IssuerSigningKeyResolver GetSigningKeyResolver(ServiceProvider provider) =>
        provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(BotConfig.DefaultSectionName)
            .TokenValidationParameters.IssuerSigningKeyResolver;

    private static IEnumerable<SecurityKey> ResolveBotFrameworkKeys(IssuerSigningKeyResolver resolver, string kid)
    {
        string token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Issuer = BotFrameworkIssuer });
        return resolver(token, new JsonWebToken(token), kid, new TokenValidationParameters());
    }

    // The unknown key starts a background reload; validations after it completes see the new key.
    private static async Task<IEnumerable<SecurityKey>> ResolveUntilKeyIsFoundAsync(IssuerSigningKeyResolver resolver, string kid)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        IEnumerable<SecurityKey> keys = ResolveBotFrameworkKeys(resolver, kid);
        while (!keys.Any(key => key.KeyId == kid) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            keys = ResolveBotFrameworkKeys(resolver, kid);
        }

        return keys;
    }

    /// <summary>
    /// Serves the Bot Framework OpenID metadata and key list from memory.
    /// </summary>
    private sealed class BotFrameworkKeyEndpoint : HttpMessageHandler
    {
        private const string KeysUrl = "https://login.botframework.com/v1/.well-known/keys";
        private readonly List<RsaSecurityKey> _keys = [];
        private int _keyRequestCount;

        public int FailNextRequests { get; set; }

        public int KeyRequestCount => Volatile.Read(ref _keyRequestCount);

        public void Publish(string keyId)
        {
            lock (_keys)
            {
                _keys.Add(CreateRsaKey(keyId));
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailNextRequests > 0)
            {
                FailNextRequests--;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            string json;
            if (request.RequestUri!.AbsoluteUri == KeysUrl)
            {
                Interlocked.Increment(ref _keyRequestCount);
                json = CreateKeySet();
            }
            else
            {
                json = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["issuer"] = BotFrameworkIssuer,
                    ["jwks_uri"] = KeysUrl,
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }

        private string CreateKeySet()
        {
            lock (_keys)
            {
                return JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["keys"] = _keys.Select(key =>
                    {
                        RSAParameters parameters = key.Rsa.ExportParameters(includePrivateParameters: false);
                        return new Dictionary<string, string>
                        {
                            ["kty"] = "RSA",
                            ["use"] = "sig",
                            ["kid"] = key.KeyId,
                            ["n"] = Base64UrlEncoder.Encode(parameters.Modulus),
                            ["e"] = Base64UrlEncoder.Encode(parameters.Exponent),
                        };
                    }).ToArray(),
                });
            }
        }
    }
}
