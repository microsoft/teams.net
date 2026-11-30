// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Moq;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── At startup: the credential check ──

    private const string ManagedIdentityCredential = $"the managed identity {ClientId}";
    private const string FicCredential = "a federated identity credential through the managed identity not-a-real-identity";
    private const string SystemFicCredential = "a federated identity credential through the system-assigned managed identity";

    [Theory]
    [InlineData("AzureAd", "", ManagedIdentityCredential, ManagedIdentityCredential)]
    [InlineData("AzureAd", "fic", FicCredential, FicCredential)]
    [InlineData("AzureAd", "secret,fic", "a client secret", FicCredential)]
    [InlineData("AzureAd", "system-fic", SystemFicCredential, SystemFicCredential)]
    [InlineData("AzureAd", "secret,system-fic", "a client secret", SystemFicCredential)]
    [InlineData("AzureAd", "assertion-file", "a signed assertion from the file in AzureAd:ClientCredentials:0", "a signed assertion from the file in AzureAd:ClientCredentials:0")]
    [InlineData("AzureAd", "secret,assertion-file", "a client secret", "a signed assertion from the file in AzureAd:ClientCredentials:1")]
    [InlineData("AzureAd", "custom", "a custom signed assertion", "a custom signed assertion")]
    [InlineData("AzureAd", "secret,custom", "a client secret", "a custom signed assertion")]
    [InlineData("AzureAd", "certificate", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("AzureAd", "secret,certificate", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("AzureAd", "certificate,secret", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("AzureAd", "certificate,fic", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("AzureAd", "fic,certificate", FicCredential, FicCredential)]
    [InlineData("AzureAd", "pem,secret", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("AzureAd", "secret,encrypted-pem", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("CustomBot", "secret,pem", "a client secret", "the certificate from CustomBot:ClientCredentials:1")]
    [InlineData("CustomBot", "", ManagedIdentityCredential, ManagedIdentityCredential)]
    public async Task AtStartup_LogsTheCredentialForTheBotsTokens_AndTheOneForSharePoint(string section, string configured, string botCredential, string sharePointCredential)
    {
        using BotSettings settings = BotSettings.With(configured, section);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(section), logger);

        await StartAsync(services);

        Assert.Equal([L1(settings.Fill(botCredential)), L2(settings.Fill(sharePointCredential))], Logged(logger));
    }

    /// <summary>
    /// A certificate that doesn't load is logged once, by the check, which loads only the SharePoint options' copy of it. When downloads have nothing
    /// else to use, that error is the only line about their credential. Otherwise the next credential that works is named.
    /// </summary>
    [Theory]
    [InlineData("missing-pem", 0, "the certificate from AzureAd:ClientCredentials:0", null)]
    [InlineData("missing-pem,secret", 0, "a client secret", null)]
    [InlineData("secret,missing-pem", 1, "a client secret", null)]
    [InlineData("secret,missing-pem,fic", 1, "a client secret", FicCredential)]
    [InlineData("missing-pem,pem", 0, "the certificate from AzureAd:ClientCredentials:1", "the certificate from AzureAd:ClientCredentials:1")]
    public async Task AtStartup_LogsACertificateThatDoesNotLoad_ThenTheCredentialsUsed(string configured, int entry, string botCredential, string? sharePointCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger);

        await StartAsync(services);

        (LogLevel, int, string)[] expected =
        [
            L4($"AzureAd:ClientCredentials:{entry}", settings.Fill($"the file {{p{entry}}} doesn't exist")),
            L1(settings.Fill(botCredential)),
        ];
        Assert.Equal(sharePointCredential is null ? expected : [.. expected, L2(settings.Fill(sharePointCredential))], Logged(logger));
    }

    [Theory]
    [InlineData("encrypted-pem-without-password", "the private key is encrypted. Set AzureAd:ClientCredentials:1:CertificatePassword")]
    [InlineData("wrong-password-pem", "the password is wrong or the file is damaged")]
    [InlineData("wrong-password-certificate", "the password is wrong or the file is damaged")]
    [InlineData("bad-base64", "AzureAd:ClientCredentials:1:Base64EncodedValue isn't valid base64")]
    [InlineData("ec-pfx", PathCertificateLoader.NotRsaMessage)]
    [InlineData("wrong-password-pfx", "the password is wrong or the file is damaged")]
    [InlineData("no-key-pfx", "the file has no private key")]
    [InlineData("missing-pfx", "the file {p1} doesn't exist")]
    [InlineData("missing-pem", "the file {p1} doesn't exist")]
    public async Task AtStartup_SaysWhyTheCertificateDidNotLoad(string kind, string reason)
    {
        using BotSettings settings = BotSettings.With("secret," + kind);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger);

        await StartAsync(services);

        Assert.Equal([L4("AzureAd:ClientCredentials:1", settings.Fill(reason)), L1("a client secret")], Logged(logger));
    }

    /// <summary>A certificate is named by the setting it was loaded from, never by its thumbprint.</summary>
    [Fact]
    public async Task AtStartup_NamesTheCertificateBySetting_WithoutItsThumbprint()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger);

        await StartAsync(services);

        LogEntry line = Assert.Single(logger.Entries, e => e.EventId == 65);
        Assert.Equal("Using the certificate from AzureAd:ClientCredentials:1 for file downloads.", line.Message);
        Assert.DoesNotContain(settings.Certificate(1).GetCertHashString(), line.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Only the SharePoint options' copy is loaded at startup. The bot's own options load theirs when they're first used, as they do in the release.
    /// </summary>
    [Fact]
    public async Task AtStartup_LoadsTheCertificateIntoTheSharePointOptions_Only()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), new RecordingLogger());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        await StartAsync(services);

        Assert.Null(monitor.Get("AzureAd").ClientCredentials!.Single(c => c.CredentialType == CredentialType.Certificate).Certificate);
        Assert.Equal(settings.Certificate(1).GetCertHashString(), Assert.Single(monitor.Get("AzureAd.SharePoint").ClientCredentials!).Certificate?.Thumbprint);
    }

    /// <summary>Each client registered against the section runs the registration again. The check is still added and run once.</summary>
    [Fact]
    public async Task RunsTheCheckOnce_WhenSeveralRegistrationsUseTheSameSection()
    {
        using BotSettings settings = BotSettings.With("secret,certificate");
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(
            settings.Config,
            s => s.AddConversationClient().AddUserTokenClient().AddBotApplication(),
            logger,
            acquirer.Header.Object);

        Assert.Single(services.GetServices<IHostedService>().OfType<CredentialCheck>());

        await StartAsync(services);
        await services.GetRequiredKeyedService<BotTokenProvider>("AzureAd").GetAppTokenAsync(BotScope);
        await services.GetRequiredKeyedService<BotTokenProvider>("AzureAd").GetSharePointTokenAsync(SharePointScope, FileTenant);

        Assert.Equal([L1("a client secret"), L2(settings.Fill("the certificate from AzureAd:ClientCredentials:1"))], Logged(logger));
    }

    [Fact]
    public async Task ChecksEachSection_OnItsOwn()
    {
        using BotSettings settings = BotSettings.With("secret,certificate");

        foreach ((string key, string? value) in Section("CustomBot", "secret"))
        {
            settings.Config[key] = value;
        }

        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddConversationClient("AzureAd").AddConversationClient("CustomBot"), logger);

        await StartAsync(services);

        Assert.Equal(
            [
                L1("a client secret"),
                L2(settings.Fill("the certificate from AzureAd:ClientCredentials:1")),
                L1("a client secret"),
                L3(FixFor("CustomBot")),
            ],
            Logged(logger));
    }

    /// <summary>Settings from the legacy Teams section can only hold a client secret, so the fix says to move them first.</summary>
    [Theory]
    [InlineData("AzureAd", false)]
    [InlineData("CustomBot", false)]
    [InlineData("AzureAd", true)]
    [InlineData("CustomBot", true)]
    public async Task AtStartup_WarnsThereIsNoCredentialForSharePoint_WithTheFixForTheSection(string section, bool legacy)
    {
        RecordingLogger logger = new();
        using ServiceProvider services = Services(legacy ? LegacyTeamsSection() : Section(section, "secret"), s => s.AddBotApplication(section), logger);

        await StartAsync(services);

        Assert.Equal([L1("a client secret"), L3(FixFor(section, legacy))], Logged(logger));
    }

    [Fact]
    public async Task LogsAtDebug_AndDoesNotThrow_WhenTheCheckItselfFails()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(Section("AzureAd", "secret,certificate")).Build();
        Mock<IOptionsMonitor<MicrosoftIdentityApplicationOptions>> monitor = new();
        monitor.Setup(m => m.Get(It.IsAny<string>())).Throws(new InvalidOperationException("not-a-real-failure"));
        RecordingLogger logger = new();
        CredentialCheck check = new(
            new BotConfig { ClientId = ClientId, SectionName = "AzureAd", MsalConfigurationSection = configuration.GetSection("AzureAd") },
            monitor.Object,
            null,
            new DefaultCredentialsLoader(),
            logger);

        await check.StartAsync(CancellationToken.None);
        await check.RunOnceAsync(CancellationToken.None);

        Assert.Equal([(LogLevel.Debug, 69, "Couldn't check the credentials in AzureAd:ClientCredentials: not-a-real-failure")], Logged(logger));
    }

    /// <summary>The host stops waiting for the check when it cancels startup, and the check still finishes on its own for the token requests that wait on it.</summary>
    [Fact]
    public async Task StopsWaitingForTheCheck_WhenTheHostCancelsStartup()
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            TaskCompletionSource loading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<ICredentialsLoader> loader = new();
            loader
                .Setup(l => l.LoadCredentialsIfNeededAsync(It.IsAny<CredentialDescription>(), It.IsAny<CredentialSourceLoaderParameters?>()))
                .Returns(loading.Task);
            FakeOptionsMonitor<MicrosoftIdentityApplicationOptions> options = new(new()
            {
                ["AzureAd"] = SharePointOptions("secret,certificate"),
                ["AzureAd.SharePoint"] = SharePointOptions("certificate"),
            });
            CredentialCheck check = new(new BotConfig { ClientId = ClientId, SectionName = "AzureAd" }, options, null, loader.Object, new RecordingLogger());

            using CancellationTokenSource cancellation = new();
            Task start = check.StartAsync(cancellation.Token);
            Assert.False(start.IsCompleted);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(10)));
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
    public async Task RunsTheCheckOnce_WhenTheFirstRequestsComeTogether_BeforeTheHostStarts()
    {
        using BotSettings settings = BotSettings.With("secret,certificate");
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i % 2 == 0
            ? provider.GetAppTokenAsync(BotScope)
            : provider.GetSharePointTokenAsync(SharePointScope, FileTenant))));

        Assert.Equal(8, acquirer.Requests.Count);
        Assert.Equal([L1("a client secret"), L2(settings.Fill("the certificate from AzureAd:ClientCredentials:1"))], Logged(logger));
    }

    /// <summary>
    /// <see cref="BotTokenProvider.GetAppTokenAsync"/> runs no check and loads no certificate, so a bot that never downloads a file does what it did on the release.
    /// The check runs when the host starts, or on the first SharePoint token request.
    /// </summary>
    [Fact]
    public async Task GetAppTokenAsync_DoesNotRunTheCheck_OrLoadACertificate()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger, acquirer.Header.Object);
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        Assert.Equal(SecretIssuedToken, await services.GetRequiredKeyedService<BotTokenProvider>("AzureAd").GetAppTokenAsync(BotScope));

        Assert.Empty(logger.Entries);
        Assert.False(services.GetRequiredKeyedService<CredentialCheck>("AzureAd").Completed);
        Assert.All(monitor.Get("AzureAd.SharePoint").ClientCredentials!, c => Assert.Null(c.Certificate));
        Assert.Equal("AzureAd", Assert.Single(acquirer.Requests).AuthenticationOptionsName);
    }

    [Fact]
    public async Task RunsTheCheckOnTheFirstSharePointTokenRequest_WhenTheHostNeverStarted()
    {
        using BotSettings settings = BotSettings.With("secret,missing-pem");
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(settings.Config, s => s.AddBotApplication(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        Assert.Equal(CertificateIssuedToken, await provider.GetAppTokenAsync(BotScope));
        Assert.Empty(logger.Entries);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal([L4("AzureAd:ClientCredentials:1", settings.Fill("the file {p1} doesn't exist")), L1("a client secret")], Logged(logger));
    }

    [Fact]
    public async Task HasNoCheck_WhenTheBotHasNoClientId()
    {
        RecordingLogger logger = new();
        using ServiceProvider services = Services(new(), s => s.AddConversationClient(), logger);

        Assert.Null(services.GetKeyedService<CredentialCheck>("AzureAd"));
        Assert.Empty(services.GetServices<IHostedService>().OfType<CredentialCheck>());

        await StartAsync(services);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task RunsTheCheck_WhenTheHostStarts()
    {
        using BotSettings settings = BotSettings.With("secret,certificate");
        RecordingLogger logger = new();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(settings.Config);
        builder.Logging.ClearProviders().AddProvider(new RecordingLoggerProvider(logger)).SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddBotApplication();
        using IHost host = builder.Build();

        await host.StartAsync();
        await host.StopAsync();

        Assert.Equal([L1("a client secret"), L2(settings.Fill("the certificate from AzureAd:ClientCredentials:1"))], Logged(logger));
    }
}
