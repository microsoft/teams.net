// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Moq;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── File downloads: one warning when they go without a SharePoint token ──

    /// <summary>The SharePoint credential of <see cref="DownloadProvider"/>, as the warning names it.</summary>
    private const string DownloadCredential = "the certificate from AzureAd:ClientCredentials:0";

    /// <summary>A bot with a client secret and a certificate, so SharePoint tokens come from the certificate.</summary>
    private static BotTokenProvider DownloadProvider(Acquirer acquirer, RecordingLogger logger)
        => Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret,certificate"));

    [Theory]
    [InlineData("throws", "not-a-real-failure")]
    [InlineData("does not load", "Couldn't load the certificate from AzureAd:ClientCredentials:0: the file not-a-real-certificate.pfx doesn't exist")]
    [InlineData("does not load, aggregated", "Couldn't load the certificate from AzureAd:ClientCredentials:0: the file not-a-real-certificate.pfx doesn't exist")]
    [InlineData("is refused", "AADSTS700027: not-a-real-failure")]
    [InlineData("is refused by Entra", "invalid_client: AADSTS700027: not-a-real-failure")]
    [InlineData("is refused, not JSON", "not-a-real-message")]
    public async Task Download_WarnsOnce_AndLetsTheErrorThroughEachTime_WhenTheSharePointCredentialFails(string failure, string reason)
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => Fail(failure);
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        Exception first = await Assert.ThrowsAnyAsync<Exception>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Exception second = await Assert.ThrowsAnyAsync<Exception>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, "other-tenant"));

        Assert.Equal((first.GetType(), first.Message), (second.GetType(), second.Message));
        Assert.Equal([FileTenant, "other-tenant"], acquirer.Requests.Select(r => r.Tenant));
        Assert.All(acquirer.Requests, r => Assert.Equal("AzureAd.SharePoint", r.AuthenticationOptionsName));
        Assert.Equal([L9(DownloadCredential, reason)], Logged(logger));
    }

    [Fact]
    public async Task Download_WarnsOnce_AndReturnsNothingEachTime_WhenTheSharePointCredentialReturnsNothing()
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => string.Empty;
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        Assert.Equal(string.Empty, await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Assert.Equal(string.Empty, await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Equal(2, acquirer.Requests.Count);
        Assert.Equal([L9(DownloadCredential, "no token was returned")], Logged(logger));
    }

    /// <summary>
    /// A download and <see cref="BotTokenProvider.GetAppTokenAsync"/> each warn once, whichever comes first. <see cref="BotTokenProvider.GetAppTokenAsync"/>
    /// acquires with the bot's own options, so the SharePoint credential failing doesn't change what it returns.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_WarnsApartFromGetAppTokenAsync_WhicheverComesFirst(bool downloadsFirst)
    {
        Acquirer acquirer = new(SecretIssuedToken);
        acquirer.Respond = options => options.AuthenticationOptionsName == "AzureAd.SharePoint" ? throw new InvalidOperationException("not-a-real-failure") : (string?)null;
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        async Task DownloadTwiceAsync()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        }

        async Task GetAppTokenTwiceAsync()
        {
            Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
            Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
        }

        if (downloadsFirst)
        {
            await DownloadTwiceAsync();
            await GetAppTokenTwiceAsync();
        }
        else
        {
            await GetAppTokenTwiceAsync();
            await DownloadTwiceAsync();
        }

        string[] downloads = ["AzureAd.SharePoint", "AzureAd.SharePoint"];
        string[] appTokens = ["AzureAd", "AzureAd"];
        string[] expectedRequests = downloadsFirst ? [.. downloads, .. appTokens] : [.. appTokens, .. downloads];
        Assert.Equal(expectedRequests, acquirer.Requests.Select(r => r.AuthenticationOptionsName));

        (LogLevel, int, string) download = L9(DownloadCredential, "not-a-real-failure");
        (LogLevel, int, string)[] expected = downloadsFirst ? [download, L5()] : [L5(), download];
        Assert.Equal(expected, Logged(logger));
    }

    /// <summary>A certificate that loaded is named by its setting, so the warning says which one Entra refused.</summary>
    [Fact]
    public async Task Download_NamesTheCertificateBySetting_WhenItLoadedButFailed()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        MicrosoftIdentityApplicationOptions sharePoint = SharePointOptions("certificate");
        sharePoint.ClientCredentials!.First().Certificate = certificate.Certificate;
        Acquirer acquirer = new();
        acquirer.Respond = _ => throw new InvalidOperationException("not-a-real-failure");
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, sharePoint, main: SharePointOptions("secret,certificate"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Equal([L9("the certificate from AzureAd:ClientCredentials:0", "not-a-real-failure")], Logged(logger));
    }

    /// <summary>
    /// The SharePoint options share the token cache with the bot's own options, so the cache can hand back a token <see cref="BotTokenProvider.GetAppTokenAsync"/>
    /// got with the secret. A download skips it and asks again, which gets one from the SharePoint credential.
    /// </summary>
    [Fact]
    public async Task Download_SkipsTheTokenCache_WhenItReturnsATokenIssuedForASecret()
    {
        Acquirer acquirer = new(SecretIssuedToken, CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Equal([false, true], acquirer.Requests.Select(r => r.ForceRefresh));
        Assert.All(acquirer.Requests, r => Assert.Equal(("AzureAd.SharePoint", FileTenant), (r.AuthenticationOptionsName, r.Tenant)));
        Assert.Empty(logger.Entries);
    }

    /// <summary>Developer code calling <see cref="BotTokenProvider.GetSharePointTokenAsync"/> gets the error, and handles it. Only a download warns.</summary>
    [Fact]
    public async Task GetSharePointTokenAsync_DoesNotWarn_WhenItThrows()
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => throw new InvalidOperationException("not-a-real-failure");
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Empty(logger.Entries);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Assert.Equal([L9(DownloadCredential, "not-a-real-failure")], Logged(logger));
    }

    [Fact]
    public async Task GetSharePointTokenAsync_DoesNotWarn_WhenItReturnsNothing()
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => string.Empty;
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        Assert.Equal(string.Empty, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Download_ReturnsNothing_WithoutARequestOrAWarning_WhenThereIsNoSharePointCredential()
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(string.Empty), main: SharePointOptions("secret"));

        Assert.Null(await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Assert.Null(await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Download_DoesNotWarn_WhenTheCallerCancels()
    {
        using CancellationTokenSource cancellation = new();
        Acquirer acquirer = new();
        acquirer.Respond = _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant, cancellation.Token));

        Assert.Empty(logger.Entries);
    }

    /// <summary>
    /// A token request waits for the credential check, which can wait on a certificate load. A caller that gives up meanwhile isn't held until the load
    /// ends, and the check still finishes on its own.
    /// </summary>
    [Fact]
    public async Task Download_StopsWaitingForTheCredentialCheck_WhenTheCallerCancels()
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            TaskCompletionSource loading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<ICredentialsLoader> loader = new();
            loader
                .Setup(l => l.LoadCredentialsIfNeededAsync(It.IsAny<CredentialDescription>(), It.IsAny<CredentialSourceLoaderParameters?>()))
                .Returns(loading.Task);

            RecordingLogger logger = new();
            FakeOptionsMonitor<MicrosoftIdentityApplicationOptions> options = new(new()
            {
                ["AzureAd"] = SharePointOptions("secret,certificate"),
                ["AzureAd.SharePoint"] = SharePointOptions("certificate"),
            });
            CredentialCheck check = new(new BotConfig { ClientId = ClientId, SectionName = "AzureAd" }, options, null, loader.Object, logger);
            Acquirer acquirer = new(CertificateIssuedToken);
            BotTokenProvider provider = new(acquirer.Header.Object, "AzureAd", null) { ApplicationOptions = options, Logger = logger, CredentialCheck = check };

            using CancellationTokenSource cancellation = new();
            Task<string?> download = provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant, cancellation.Token);
            Assert.False(download.IsCompleted);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Empty(acquirer.Requests);
            Assert.False(check.Completed);

            loading.SetResult();
            await check.RunOnceAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(check.Completed);
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    [Fact]
    public async Task Download_DoesNotWarn_WhenItGetsAToken()
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Assert.Empty(logger.Entries);
    }

    /// <summary>SharePoint doesn't support tokens issued for a client secret for file downloads, so the download gets none: the provider throws, and warns once that the download had no token, saying why.</summary>
    [Fact]
    public async Task Download_ThrowsAndWarnsOnce_WhenItKeepsGettingATokenIssuedForASecret()
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = DownloadProvider(acquirer, logger);

        await Assert.ThrowsAsync<SharePointClientSecretTokenException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<SharePointClientSecretTokenException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        // Each download skips the cache once, then gives up.
        Assert.Equal([false, true, false, true], acquirer.Requests.Select(r => r.ForceRefresh));

        LogEntry warning = Assert.Single(logger.Entries);
        Assert.Equal((LogLevel.Warning, 63), (warning.Level, warning.EventId));
        Assert.Contains("issued for a client secret", warning.Message);
    }

    /// <summary>
    /// A certificate Entra refuses, for example because it expired or isn't registered on the app. Microsoft.Identity.Web tries it twice for each
    /// download, and the warning carries Entra's error code and description.
    /// </summary>
    [Fact]
    public async Task OnTheWire_Download_WarnsOnceWithEntrasError_WhenEntraRefusesTheCertificate()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        await using WireBot bot = new(settings);
        bot.Entra.Fail = r => !r.UsedSecret;
        await bot.StartAsync();

        Microsoft.Identity.Client.MsalServiceException first = await Assert.ThrowsAsync<Microsoft.Identity.Client.MsalServiceException>(
            () => bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<Microsoft.Identity.Client.MsalServiceException>(() => bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Equal("invalid_client", first.ErrorCode);
        Assert.Equal(4, bot.Entra.TokenRequests.Count);
        Assert.All(bot.Entra.TokenRequests, r => VerifiedAssertion(r, settings.Certificate(1)));

        string credential = settings.Fill("the certificate from AzureAd:ClientCredentials:1");
        Assert.Equal(
            [
                L1("a client secret"),
                L2(credential),
                L9(credential, "invalid_client: " + FakeEntra.CertificateNotRegisteredDescription),
            ],
            Logged(bot.Logger));
    }

    [Fact]
    public async Task OnTheWire_Download_WarnsOnceWithTheLoadError_WhenTheCertificateDoesNotLoad()
    {
        using BotSettings settings = BotSettings.With("missing-pem,secret");
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Empty(bot.Entra.TokenRequests);

        string notLoaded = "the certificate from AzureAd:ClientCredentials:0";
        Assert.Equal(
            [
                L4("AzureAd:ClientCredentials:0", settings.Fill("the file {p0} doesn't exist")),
                L1("a client secret"),
                L9(notLoaded, settings.Fill("Couldn't load the certificate from AzureAd:ClientCredentials:0: the file {p0} doesn't exist")),
            ],
            Logged(bot.Logger));
    }

    /// <summary>A certificate with no private key or a key that isn't RSA is skipped, so the next credential gets the SharePoint token.</summary>
    [Theory]
    [InlineData("secret,ec-pfx,pem", PathCertificateLoader.NotRsaMessage)]
    [InlineData("secret,no-key-pfx,pem", "the file has no private key")]
    public async Task OnTheWire_Download_UsesTheNextCredential_WhenTheCertificateCannotBeUsed(string configured, string reason)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        string? token = await bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant);

        Assert.False(BotTokenProvider.IsIssuedForClientSecret(token!));
        AssertSentWith(settings, Assert.Single(bot.Entra.TokenRequests), 2);
        Assert.Equal(
            [
                L4("AzureAd:ClientCredentials:1", reason),
                L1("a client secret"),
                L2(settings.Fill("the certificate from AzureAd:ClientCredentials:2")),
            ],
            Logged(bot.Logger));
    }

    /// <summary>With no other credential, the download warns with the startup check's reason rather than MSAL's, without a request.</summary>
    [Theory]
    [InlineData("secret,ec-pfx", PathCertificateLoader.NotRsaMessage)]
    [InlineData("secret,no-key-pfx", "the file has no private key")]
    public async Task OnTheWire_Download_WarnsWhyTheCertificateCannotBeUsed_WhenItIsTheOnlyOne(string configured, string reason)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Empty(bot.Entra.TokenRequests);
        Assert.Equal(
            [
                L4("AzureAd:ClientCredentials:1", reason),
                L1("a client secret"),
                L9("the certificate from AzureAd:ClientCredentials:1", "Couldn't load the certificate from AzureAd:ClientCredentials:1: " + reason),
            ],
            Logged(bot.Logger));
    }
}
