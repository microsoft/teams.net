// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Core.Hosting;
using Microsoft.Teams.Core.Schema;
using Moq;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── Agentic users: the app's credentials, as before ──

    private const string AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f";
    private const string TokenExchangeScope = "api://AzureADTokenExchange/.default";
    private const string AgenticBotScope = "https://botapi.skype.com/.default";

    // Identity.Web keeps agentic apps' tokens in MSAL's shared static cache, so each test uses a new agentic app.
    private static AgenticIdentity AgenticUser() => new() { AgenticAppId = Guid.NewGuid().ToString(), AgenticUserId = AgenticUserId };

    /// <summary>Which of the fake Entra's tokens this is, counting from 1.</summary>
    private static int Issued(string token)
    {
        using JsonDocument claims = JsonDocument.Parse(Base64UrlDecode(token.Split('.')[1]));

        return claims.RootElement.GetProperty("n").GetInt32();
    }

    /// <summary>
    /// Checks the three requests behind an agentic user's token, all in the app's own tenant: the app's credentials get a token for the agentic app with the
    /// given credential, the agentic app gets its own token with that one, and the user's token is exchanged for both.
    /// </summary>
    private static void AssertAgenticUserRequests(
        BotSettings settings, IReadOnlyList<TokenRequest> requests, AgenticIdentity agentic, string botCredential, string scope)
    {
        Assert.Equal(3, requests.Count);
        Assert.All(requests, r => Assert.Equal(HomeTenant, r.Tenant));
        Assert.All(requests, r => Assert.DoesNotContain("sharepoint", r.Form["scope"], StringComparison.OrdinalIgnoreCase));

        TokenRequest bot = requests[0];
        Assert.Equal(ClientId, bot.Form["client_id"]);
        Assert.Equal(TokenExchangeScope, bot.Form["scope"]);
        Assert.Equal(agentic.AgenticAppId, bot.Form["fmi_path"]);
        AssertSentWith(settings, bot, botCredential);

        TokenRequest agenticApp = requests[1];
        Assert.Equal(agentic.AgenticAppId, agenticApp.Form["client_id"]);
        Assert.Equal(TokenExchangeScope, agenticApp.Form["scope"]);
        Assert.False(agenticApp.UsedSecret);
        Assert.Equal(1, Issued(agenticApp.Form["client_assertion"]));

        TokenRequest user = requests[2];
        Assert.Equal("user_fic", user.Form["grant_type"]);
        Assert.Equal(agentic.AgenticAppId, user.Form["client_id"]);
        Assert.Equal(agentic.AgenticUserId, user.Form["user_id"]);
        Assert.Contains(scope, user.Form["scope"].Split(' '));
        Assert.False(user.UsedSecret);
        Assert.Equal(1, Issued(user.Form["client_assertion"]));
        Assert.Equal(2, Issued(user.Form["user_federated_identity_credential"]));
    }

    /// <summary>
    /// An agentic user's token comes from the app's first credential, as it did before: the client secret when a certificate is set next to it,
    /// and the certificate when it's the only one. Nothing is asked of the SharePoint options.
    /// </summary>
    [Theory]
    [InlineData("secret,certificate", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("secret,pem", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("certificate,secret", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("certificate", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    public async Task OnTheWire_GetAgenticUserTokenAsync_UsesTheBotsFirstCredential(string configured, string botCredential, string sharePointCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();
        BotTokenProvider provider = bot.Container.GetRequiredKeyedService<BotTokenProvider>(settings.Section);
        AgenticIdentity agentic = AgenticUser();

        string? token = await provider.GetAgenticUserTokenAsync(agentic, GraphScope);

        Assert.Equal(3, Issued(token!));
        AssertAgenticUserRequests(settings, bot.Entra.TokenRequests, agentic, botCredential, GraphScope);
        Assert.Equal([L1(settings.Fill(botCredential)), L2(settings.Fill(sharePointCredential))], Logged(bot.Logger));
    }

    /// <summary>Given a tenant, every request behind an agentic user's token goes to that tenant rather than the app's own.</summary>
    [Theory]
    [InlineData("secret,certificate")]
    [InlineData("certificate")]
    public async Task OnTheWire_GetAgenticUserTokenAsync_InATenant_SendsEveryRequestToThatTenant(string configured)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();
        BotTokenProvider provider = bot.Container.GetRequiredKeyedService<BotTokenProvider>(settings.Section);

        string? token = await provider.GetAgenticUserTokenAsync(AgenticUser(), GraphScope, FileTenant);

        Assert.Equal(3, Issued(token!));
        Assert.Equal(3, bot.Entra.TokenRequests.Count);
        Assert.All(bot.Entra.TokenRequests, r => Assert.Equal(FileTenant, r.Tenant));
    }

    /// <summary>The bot's replies on an agentic user's behalf get their token the same way, through <see cref="BotAuthenticationHandler"/>.</summary>
    [Theory]
    [InlineData("secret,certificate", "a client secret")]
    [InlineData("certificate", "the certificate from AzureAd:ClientCredentials:0")]
    public async Task OnTheWire_AgenticRepliesUseTheBotsFirstCredential(string configured, string botCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();
        BotApi botApi = new();
        BotAuthenticationHandler handler = new(
            bot.Container.GetRequiredService<IAuthorizationHeaderProvider>(),
            NullLogger<BotAuthenticationHandler>.Instance,
            settings.Section,
            bot.Container.GetService<IOptionsMonitor<ManagedIdentityOptions>>())
        {
            InnerHandler = botApi,
        };
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage request = new(HttpMethod.Post, "https://smba.trafficmanager.net/amer/v3/conversations/a/activities");
        AgenticIdentity agentic = AgenticUser();
        request.Options.Set(BotAuthenticationHandler.AgenticIdentityKey, agentic);

        using HttpResponseMessage response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(3, Issued(botApi.Token!));
        AssertAgenticUserRequests(settings, bot.Entra.TokenRequests, agentic, botCredential, AgenticBotScope);
    }

    /// <summary>
    /// An agentic app instance's own app-only token: the bot gets a token for the agentic app with its first credential, then the agentic app
    /// gets the SharePoint token with that one, in the file's tenant. Nothing is asked of the SharePoint options.
    /// </summary>
    [Theory]
    [InlineData("secret,certificate", "a client secret")]
    [InlineData("certificate", "the certificate from AzureAd:ClientCredentials:0")]
    public async Task OnTheWire_GetAgenticAppTokenAsync_GetsTheAgenticAppsOwnToken(string configured, string botCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();
        BotTokenProvider provider = bot.Container.GetRequiredKeyedService<BotTokenProvider>(settings.Section);
        string agenticAppId = Guid.NewGuid().ToString();

        string? token = await provider.GetAgenticAppTokenAsync(agenticAppId, SharePointScope, FileTenant);

        Assert.Equal(2, Issued(token!));
        Assert.Equal(2, bot.Entra.TokenRequests.Count);
        Assert.All(bot.Entra.TokenRequests, r => Assert.Equal(FileTenant, r.Tenant));

        TokenRequest blueprint = bot.Entra.TokenRequests[0];
        Assert.Equal(ClientId, blueprint.Form["client_id"]);
        Assert.Equal(TokenExchangeScope, blueprint.Form["scope"]);
        Assert.Equal(agenticAppId, blueprint.Form["fmi_path"]);
        AssertSentWith(settings, blueprint, botCredential);

        TokenRequest agenticApp = bot.Entra.TokenRequests[1];
        Assert.Equal("client_credentials", agenticApp.Form["grant_type"]);
        Assert.Equal(agenticAppId, agenticApp.Form["client_id"]);
        Assert.Equal(SharePointScope, agenticApp.Form["scope"]);
        Assert.False(agenticApp.UsedSecret);
        Assert.Equal(1, Issued(agenticApp.Form["client_assertion"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GetAgenticAppTokenAsync_ReturnsNull_WithoutAcquiring_WhenThereIsNoAgenticAppId(string? agenticAppId)
    {
        Acquirer acquirer = new(SecretIssuedToken);

        Assert.Null(await new BotTokenProvider(acquirer.Header.Object).GetAgenticAppTokenAsync(agenticAppId!, SharePointScope, FileTenant));
        Assert.Empty(acquirer.Requests);
    }

    [Fact]
    public async Task GetAppTokenAsync_NeverCallsTheAgenticMethods()
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(BotScope));

        acquirer.Header.Verify(
            h => h.CreateAuthorizationHeaderAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal(["AzureAd", "AzureAd"], acquirer.Requests.Select(r => r.AuthenticationOptionsName));

        // The agentic methods name the agentic app instance or agentic user in the request's extra parameters, and none of these requests has any.
        AuthorizationHeaderProviderOptions agentic = BotTokenProvider.CreateOptions("AzureAd", null, out _);
        agentic.WithAgentUserIdentity(AgenticUser().AgenticAppId!, Guid.Parse(AgenticUserId));
        Assert.NotEmpty(agentic.AcquireTokenOptions.ExtraParameters!);
        Assert.All(acquirer.Requests, r => Assert.True(r.ExtraParameters is null or { Count: 0 }));
        Assert.Equal([L5()], Logged(logger));
    }

    /// <summary>Stands in for the Bot Framework API, and keeps the token it was sent.</summary>
    private sealed class BotApi : HttpMessageHandler
    {
        public string? Token { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Token = request.Headers.Authorization?.Parameter;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
