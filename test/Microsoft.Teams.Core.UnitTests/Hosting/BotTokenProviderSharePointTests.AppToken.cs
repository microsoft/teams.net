// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Core.Hosting;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── GetAppTokenAsync: what the release does, plus one warning ──

    [Theory]
    [InlineData("https://contoso.sharepoint.com/.default")]
    [InlineData("https://contoso.sharepoint.us/.default")]
    [InlineData("https://contoso.sharepoint-mil.us/.default")]
    [InlineData("https://contoso.sharepoint.cn/.default")]
    [InlineData("https://contoso-my.sharepoint.com/.default")]
    [InlineData("https://Contoso.SharePoint.COM/.default")]
    [InlineData("https://contoso.sharepoint.com./.default")]
    [InlineData("https://contoso.sharepoint.com:443/.default")]
    [InlineData("http://contoso.sharepoint.com/.default")]
    [InlineData("https://contoso.sharepoint.com/Sites.Read.All")]
    [InlineData("00000003-0000-0ff1-ce00-000000000000/.default")]
    [InlineData("00000003-0000-0FF1-CE00-000000000000/.default")]
    [InlineData("api://00000003-0000-0ff1-ce00-000000000000/.default")]
    [InlineData("API://00000003-0000-0ff1-ce00-000000000000/.default")]
    [InlineData("00000003-0000-0ff1-ce00-000000000000")]
    public void IsSharePointScope_True(string scope) => Assert.True(BotTokenProvider.IsSharePointScope(scope));

    [Theory]
    [InlineData("https://contoso.sharepoint.com.evil.com/.default")]
    [InlineData("https://sharepoint.com/.default")]
    [InlineData("https://evilsharepoint.com/.default")]
    [InlineData("https://contoso.sharepoint.org/.default")]
    [InlineData("contoso.sharepoint.com/.default")]
    [InlineData("ftp://contoso.sharepoint.com/.default")]
    [InlineData("00000003-0000-0ff1-ce00-0000000000001/.default")]
    [InlineData("00000003-0000-0ff1-ce00-000000000000x")]
    [InlineData("api://00000003-0000-0ff1-ce00-00000000000/.default")]
    [InlineData("00000003-0000-0000-c000-000000000000/.default")]
    [InlineData(GraphScope)]
    [InlineData(BotScope)]
    [InlineData("not a scope")]
    [InlineData("")]
    [InlineData(null)]
    public void IsSharePointScope_False(string? scope) => Assert.False(BotTokenProvider.IsSharePointScope(scope));

    /// <summary>
    /// <see cref="BotTokenProvider.GetAppTokenAsync"/> acquires with the bot's own options for every scope, as the release does, even when the bot also has a
    /// credential for SharePoint. When it returns a token issued for a client secret for a SharePoint scope, it warns once.
    /// </summary>
    [Theory]
    [InlineData(SharePointScope)]
    [InlineData("00000003-0000-0ff1-ce00-000000000000/.default")]
    [InlineData("https://contoso-my.sharepoint.com/.default")]
    [InlineData(BotScope)]
    [InlineData(GraphScope)]
    [InlineData("https://contoso.sharepoint.com.evil.com/.default")]
    public async Task GetAppTokenAsync_UsesTheBotsOptions_ForEveryScope(string scope)
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(scope, FileTenant));
        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(scope, FileTenant));

        Assert.Equal([scope, scope], acquirer.Scopes);
        Assert.All(acquirer.Requests, r => Assert.Equal(("AzureAd", FileTenant, false), (r.AuthenticationOptionsName, r.Tenant, r.ForceRefresh)));
        (LogLevel, int, string)[] expected = BotTokenProvider.IsSharePointScope(scope) ? [L5()] : [];
        Assert.Equal(expected, Logged(logger));
    }

    /// <summary>Without a client secret, the bot's own credential works for file downloads, so there's nothing to warn about.</summary>
    [Theory]
    [InlineData("certificate")]
    [InlineData("fic")]
    [InlineData("certificate,fic")]
    [InlineData("managed identity")]
    public async Task GetAppTokenAsync_KeepsUsingTheBotsOptions_ForASharePointScope_WhenTheBotHasNoSecret(string configured)
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        ManagedIdentityOptions? managedIdentity = configured == "managed identity" ? new() { UserAssignedClientId = ClientId } : null;
        BotTokenProvider provider = Provider(
            acquirer,
            logger,
            SharePointOptions(managedIdentity is null ? configured : ""),
            main: SharePointOptions(managedIdentity is null ? configured : ""),
            managedIdentity: managedIdentity,
            mainManagedIdentity: managedIdentity);

        Assert.Equal(CertificateIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
        Assert.Equal(CertificateIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(2, acquirer.Requests.Count);
        Assert.All(acquirer.Requests, r => Assert.Equal(
            ("AzureAd", FileTenant, managedIdentity?.UserAssignedClientId),
            (r.AuthenticationOptionsName, r.Tenant, r.ManagedIdentity?.UserAssignedClientId)));
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData("AzureAd")]
    [InlineData("CustomBot")]
    public async Task GetAppTokenAsync_ReturnsTheSecretsToken_AndWarnsOnce_WhenThereIsNoSharePointCredential(string section)
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(""), section, main: SharePointOptions("secret"));

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));

        Assert.All(acquirer.Requests, r => Assert.Equal((section, FileTenant), (r.AuthenticationOptionsName, r.Tenant)));
        Assert.Equal(2, acquirer.Requests.Count);
        Assert.Equal([L5()], Logged(logger));
    }

    /// <summary>
    /// The warning reads the claims of the token it already has: <c>appidacr</c> in a v1 token, <c>azpacr</c> in a v2 token. A token it can't read
    /// is returned as it is, with no warning and no other request.
    /// </summary>
    [Theory]
    [InlineData("v2 token issued for a secret", true)]
    [InlineData("v2 token issued for a certificate", false)]
    [InlineData("token without either claim", false)]
    [InlineData("not a JWT", false)]
    [InlineData("not base64", false)]
    [InlineData("empty", false)]
    public async Task GetAppTokenAsync_ReturnsTheTokenAsItIs_AndWarnsOnlyWhenItCanTellASecretIssuedIt(string shape, bool warns)
    {
        string token = shape switch
        {
            "v2 token issued for a secret" => Jwt("{\"azpacr\":\"1\",\"aud\":\"https://contoso.sharepoint.com\"}"),
            "v2 token issued for a certificate" => Jwt("{\"azpacr\":\"2\",\"aud\":\"https://contoso.sharepoint.com\"}"),
            "token without either claim" => Jwt("{\"aud\":\"https://contoso.sharepoint.com\"}"),
            "not a JWT" => "not-a-real-token",
            "not base64" => "a.%%%.c",
            "empty" => string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        Acquirer acquirer = new(token);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(""), main: SharePointOptions("secret"));

        Assert.Equal(token, await provider.GetAppTokenAsync(SharePointScope, FileTenant));

        Assert.Single(acquirer.Requests);
        (LogLevel, int, string)[] expected = warns ? [L5()] : [];
        Assert.Equal(expected, Logged(logger));
    }

    [Fact]
    public async Task GetAppTokenAsync_LetsItsErrorThrough_WithoutAnotherRequestOrALog()
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => throw new InvalidOperationException("not-a-real-failure");
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAppTokenAsync(SharePointScope, FileTenant));

        Assert.Equal("not-a-real-failure", error.Message);
        Assert.Equal("AzureAd", Assert.Single(acquirer.Requests).AuthenticationOptionsName);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task GetAppTokenAsync_LetsTheCancellationThrough_WithoutAnotherRequestOrALog()
    {
        using CancellationTokenSource cancellation = new();
        Acquirer acquirer = new(SecretIssuedToken);
        acquirer.Respond = _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAppTokenAsync(SharePointScope, FileTenant, cancellation.Token));

        Assert.Equal("AzureAd", Assert.Single(acquirer.Requests).AuthenticationOptionsName);
        Assert.Empty(logger.Entries);
    }

    /// <summary>The release returns whatever the token cache has, so this does too. Only the file download helpers skip a cached token issued for a secret.</summary>
    [Fact]
    public async Task GetAppTokenAsync_ReturnsATokenIssuedForASecret_WithoutSkippingTheCache()
    {
        Acquirer acquirer = new(SecretIssuedToken, CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));

        AcquireTokenOptions request = Assert.Single(acquirer.Requests);
        Assert.Equal(("AzureAd", false), (request.AuthenticationOptionsName, request.ForceRefresh));
        Assert.Equal([L5()], Logged(logger));
    }

    /// <summary>
    /// <see cref="BotTokenProvider.GetAppTokenAsync"/> doesn't run the credential check, so a bot that only calls it logs nothing apart from the one warning.
    /// </summary>
    [Theory]
    [InlineData("secret")]
    [InlineData("legacy")]
    public async Task TheRegisteredProvider_GetAppTokenAsync_WarnsOnce_WithoutRunningTheCredentialCheck(string shape)
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        Dictionary<string, string?> config = shape == "legacy" ? LegacyTeamsSection() : Section("AzureAd", "secret");
        using ServiceProvider services = Services(config, s => s.AddBotApplication(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));

        Assert.All(acquirer.Requests, r => Assert.Equal("AzureAd", r.AuthenticationOptionsName));
        Assert.False(services.GetRequiredKeyedService<CredentialCheck>("AzureAd").Completed);
        Assert.Equal([L5()], Logged(logger));
    }

    /// <summary>A failure the way the fake acquirer gives it, for the SharePoint options.</summary>
    private static string Fail(string failure)
    {
        FileNotFoundException notFound = new("the file not-a-real-certificate.pfx doesn't exist");

        return failure switch
        {
            "throws" => throw new InvalidOperationException("not-a-real-failure"),
            "returns nothing" => string.Empty,

            // As Microsoft.Identity.Web throws when no credential in the list loads.
            "does not load" => throw new ArgumentException("not-a-real-message", "clientCredentials", notFound),
            "does not load, aggregated" => throw new ArgumentException("not-a-real-message", "clientCredentials", new AggregateException(notFound)),
            "is refused" => throw new Microsoft.Identity.Client.MsalServiceException("invalid_client", "AADSTS700027: not-a-real-failure"),

            // As MSAL throws when Entra refuses the request: its advice, then Entra's description, which the reason keeps with the error code.
            "is refused by Entra" => throw new Microsoft.Identity.Client.MsalServiceException(
                "invalid_client",
                "not-a-real-advice. Original exception: AADSTS700027: not-a-real-failure")
            {
                ResponseBody = """{"error":"invalid_client","error_description":"AADSTS700027: not-a-real-failure","error_codes":[700027]}""",
            },
            "is refused, not JSON" => throw new Microsoft.Identity.Client.MsalServiceException("invalid_client", "not-a-real-message")
            {
                ResponseBody = "<html>not-a-real-page</html>",
            },
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
        };
    }
}
