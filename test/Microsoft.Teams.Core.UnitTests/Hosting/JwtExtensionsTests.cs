// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Teams.Core.Hosting;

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

    [Theory]
    [InlineData("tenant-id")]
    [InlineData(Tenant + "/v2.0/.well-known/openid-configuration?appid=other-app#")]
    [InlineData(Tenant + "/discovery/v2.0/keys?appid=other-app&")]
    [InlineData("../" + Tenant)]
    [InlineData(Tenant + "\n")]
    [InlineData("{" + Tenant + "}")]
    [InlineData("0x000000-0000-0000-0000-000000000001")]
    [InlineData("00000000-+000-0000-0000-000000000001")]
    [InlineData("00000000-0000-0000-0000-+00000000001")]
    public void ResolveSigningAuthority_ReturnsEmpty_WhenEntraTidIsNotTenantGuid(string tid)
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: $"https://login.microsoftonline.com/{tid}/v2.0",
            tid: tid,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal(string.Empty, authority);
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/00000000-0000-0000-0000-000000000099/v2.0")]
    [InlineData($"https://login.microsoftonline.com/{Tenant}/v2.0/extra")]
    [InlineData($"https://sts.windows.net/{Tenant}")]
    [InlineData($"https://login.microsoftonline.us/{Tenant}/v2.0")]
    public void ResolveSigningAuthority_ReturnsEmpty_WhenEntraIssuerDoesNotMatchTid(string iss)
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: iss,
            tid: Tenant,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal(string.Empty, authority);
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/{0}/v2.0")]
    [InlineData("https://sts.windows.net/{0}/")]
    public void ResolveSigningAuthority_AcceptsUppercaseTenantGuid(string issuerTemplate)
    {
        string tid = Tenant.ToUpperInvariant().Replace('0', 'A');
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: string.Format(System.Globalization.CultureInfo.InvariantCulture, issuerTemplate, tid),
            tid: tid,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal($"https://login.microsoftonline.com/{tid}/v2.0/.well-known/openid-configuration", authority);
    }

    [Fact]
    public void ResolveSigningAuthority_FallsBackToBotFrameworkTenant_WhenTidMissing()
    {
        string authority = JwtExtensions.ResolveSigningAuthority(
            iss: $"https://login.microsoftonline.com/{Tenant}/v2.0",
            tid: null,
            botTokenIssuer: "https://api.botframework.com",
            botOidcUrl: "https://login.botframework.com/v1/.well-known/openid-configuration",
            entraInstance: "https://login.microsoftonline.com/");

        Assert.Equal("https://login.microsoftonline.com/botframework.com/v2.0/.well-known/openid-configuration", authority);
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
}
