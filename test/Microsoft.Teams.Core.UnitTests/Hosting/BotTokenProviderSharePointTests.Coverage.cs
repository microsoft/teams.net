// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;
using Moq;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── Credential lists that a bot's settings don't give but code can, and entries Microsoft.Identity.Web has marked to skip ──

    /// <summary>An entry <see cref="Credential"/> doesn't make, or one of its entries marked to skip, as Microsoft.Identity.Web marks one that didn't load.</summary>
    private static CredentialDescription Entry(string kind) => kind switch
    {
        "skipped secret" => Skipped(Credential("secret")),
        "skipped certificate" => Skipped(Credential("certificate")),
        "skipped fic" => Skipped(Credential("fic")),
        "decrypt keys" => new() { SourceType = CredentialSource.AutoDecryptKeys },
        "system-assigned fic" => new() { SourceType = CredentialSource.SignedAssertionFromManagedIdentity },
        "assertion file" => new() { SourceType = CredentialSource.SignedAssertionFilePath },
        "custom assertion" => new() { SourceType = CredentialSource.CustomSignedAssertion },
        "vault assertion" => new() { SourceType = CredentialSource.SignedAssertionFromVault },
        _ => Credential(kind),
    };

    private static CredentialDescription Skipped(CredentialDescription credential)
    {
        credential.Skip = true;
        return credential;
    }

    private static MicrosoftIdentityApplicationOptions OptionsWith(params CredentialDescription[] credentials) => new()
    {
        ClientId = ClientId,
        ClientCredentials = credentials,
    };

    private static CredentialDescription[] Entries(string kinds) => [.. Kinds(kinds).Select(Entry)];

    [Theory]
    [InlineData("", null)]
    [InlineData("secret", "a client secret")]
    [InlineData("skipped secret", null)]
    [InlineData("decrypt keys", null)]
    [InlineData("system-assigned fic", "a federated identity credential through the system-assigned managed identity")]
    [InlineData("fic", "a federated identity credential through the managed identity not-a-real-identity")]
    [InlineData("assertion file", "a signed assertion from the file in AzureAd:ClientCredentials:0")]
    [InlineData("custom assertion", "a custom signed assertion")]
    [InlineData("vault assertion", "a signed assertion from AzureAd:ClientCredentials:0")]
    public void Describe_NamesTheEntryInUse_OrNothing_WhenNoEntryCanBeUsed(string kind, string? description)
    {
        CredentialDescription[]? credentials = kind.Length == 0 ? null : [Entry(kind)];

        Assert.Equal(description, CredentialCheck.Describe("AzureAd", credentials, null, []));
    }

    [Fact]
    public void ReasonFor_GivesTheMessageWithoutItsPeriod_WhenABase64CertificateFailsForAnotherReason()
    {
        CredentialDescription credential = new() { SourceType = CredentialSource.Base64Encoded };

        Assert.Equal("not-a-real-failure", CredentialCheck.ReasonFor(credential, "AzureAd:ClientCredentials:0", new InvalidOperationException("not-a-real-failure.")));
    }

    [Theory]
    [InlineData("certificate", "certificate")]
    [InlineData("fic", "federated_identity")]
    [InlineData("secret", "client_secret")]
    [InlineData("decrypt keys", "none")]
    [InlineData("", "none")]
    public void KindOf_GivesTheKindOfAnEntry_AndNoneForNoEntry(string kind, string expected)
        => Assert.Equal(expected, CredentialCheck.KindOf(kind.Length == 0 ? null : Entry(kind)));

    /// <summary>
    /// The SharePoint options use the first certificate or signed assertion. Once the check has loaded the certificates, an entry that didn't load or is
    /// marked to skip is passed over, and when nothing is usable it's the first, which fails when used.
    /// </summary>
    [Theory]
    [InlineData("secret,certificate", false, 1)]
    [InlineData("secret,certificate", true, 1)]
    [InlineData("skipped certificate,certificate", true, 0)]
    [InlineData("certificate,fic", true, 1)]
    [InlineData("secret", false, null)]
    [InlineData("secret", true, null)]
    public void SharePointEntryOf_GivesTheEntryMicrosoftIdentityWebUses(string kinds, bool loaded, int? expected)
    {
        CredentialDescription[] credentials = Entries(kinds);
        CredentialDescription? entry = CredentialCheck.SharePointEntryOf(OptionsWith(credentials), loaded);

        if (expected is int index)
        {
            Assert.Same(credentials[index], entry);
        }
        else
        {
            Assert.Null(entry);
        }
    }

    [Fact]
    public void SharePointEntryOf_PassesOverASkippedEntry_ToALoadedCertificate()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        CredentialDescription loaded = new() { SourceType = CredentialSource.Certificate, Certificate = certificate.Certificate };

        Assert.Same(loaded, CredentialCheck.SharePointEntryOf(OptionsWith(Entry("skipped fic"), loaded), loaded: true));
    }

    [Fact]
    public void SharePointEntryOf_IsNothing_WithoutAClientId_OrWithoutEntries()
    {
        Assert.Null(CredentialCheck.SharePointEntryOf(new() { ClientCredentials = [Credential("certificate")] }, loaded: false));
        Assert.Null(CredentialCheck.SharePointEntryOf(new() { ClientId = ClientId, ClientCredentials = null }, loaded: true));
    }

    // ── The startup check, run directly on credential lists that code can give ──

    private static CredentialCheck Check(RecordingLogger logger, MicrosoftIdentityApplicationOptions main, MicrosoftIdentityApplicationOptions sharePoint, string section = "AzureAd") => new(
        new BotConfig { ClientId = ClientId, SectionName = section },
        new FakeOptionsMonitor<MicrosoftIdentityApplicationOptions>(new() { [section] = main, [$"{section}.SharePoint"] = sharePoint }),
        null,
        new Mock<ICredentialsLoader>().Object,
        logger);

    /// <summary>
    /// An app with two bots reports each distinct set of tags once, as TypeScript and Python do. Bots configured the same way share their points,
    /// which an OpenTelemetry exporter would merge anyway, and a bot configured differently adds its own.
    /// </summary>
    [Fact]
    public async Task Check_ReportsEachDistinctPointOnce_ForAnAppWithTwoBots()
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            using TestCertificate certificate = TestCertificate.CreateRsa();
            using Measurements<int> points = new("teams.auth.credentials");

            await Check(new RecordingLogger(), new(), new(), "Bot1").RunOnceAsync(CancellationToken.None);
            await Check(new RecordingLogger(), new(), new(), "Bot2").RunOnceAsync(CancellationToken.None);
            points.RecordObservableInstruments();

            Assert.Equal(["main/none", "sharepoint/none"], points.Values.Select(p => PointOf(p.Tags)));

            await Check(new RecordingLogger(), OptionsWith(new CredentialDescription { SourceType = CredentialSource.Certificate, Certificate = certificate.Certificate }), new(), "Bot2")
                .RunOnceAsync(CancellationToken.None);
            points.RecordObservableInstruments();

            // The order of the bots isn't fixed.
            Assert.Equal(["main/certificate/other", "main/none", "sharepoint/none"], points.Values.Skip(2).Select(p => PointOf(p.Tags)).Order());
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("decrypt keys")]
    public async Task Check_LogsNothing_AndRecordsNoCredential_WhenTheBotHasNone(string kinds)
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            RecordingLogger logger = new();
            using Measurements<int> points = new("teams.auth.credentials");

            await Check(logger, kinds.Length == 0 ? new() : OptionsWith(Entries(kinds)), new()).RunOnceAsync(CancellationToken.None);
            points.RecordObservableInstruments();

            Assert.Empty(logger.Entries);
            Assert.Equal(["main/none", "sharepoint/none"], points.Values.Select(p => PointOf(p.Tags)));
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    /// <summary>
    /// A certificate in the bot's own options with no copy in the SharePoint options, such as one added in code, isn't loaded by the check. It's named
    /// by its setting, as is one Microsoft.Identity.Web has marked to skip.
    /// </summary>
    [Theory]
    [InlineData("certificate")]
    [InlineData("skipped certificate")]
    public async Task Check_NamesTheBotsCertificateBySetting_WhenItIsNotLoaded(string kind)
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            RecordingLogger logger = new();

            await Check(logger, OptionsWith(Entry(kind)), new()).RunOnceAsync(CancellationToken.None);

            Assert.Equal([L1("the certificate from AzureAd:ClientCredentials:0"), L3(Fix)], Logged(logger));
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    [Fact]
    public async Task Check_NamesTheBotsCertificateBySetting_WhenCodeGaveItLoaded()
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            using TestCertificate certificate = TestCertificate.CreateRsa();
            RecordingLogger logger = new();
            using Measurements<int> points = new("teams.auth.credentials");

            await Check(logger, OptionsWith(new CredentialDescription { SourceType = CredentialSource.Certificate, Certificate = certificate.Certificate }), new()).RunOnceAsync(CancellationToken.None);
            points.RecordObservableInstruments();

            Assert.Equal([L1("the certificate from AzureAd:ClientCredentials:0"), L3(Fix)], Logged(logger));
            Assert.Equal(["main/certificate/other", "sharepoint/none"], points.Values.Select(p => PointOf(p.Tags)));
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    [Fact]
    public async Task Check_ReportsASharePointCertificate_TheLoaderDoesNotFind()
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            RecordingLogger logger = new();

            await Check(logger, OptionsWith(Credential("certificate")), SharePointOptions("certificate")).RunOnceAsync(CancellationToken.None);

            Assert.Equal([L4("AzureAd:ClientCredentials:0", "the certificate wasn't found"), L1("the certificate from AzureAd:ClientCredentials:0")], Logged(logger));
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    // ── BotTokenProvider: SharePoint options with no credential, the download warning's wording, and a logger that throws ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_RequestsNoToken_AndLogsNothing_WhenTheSharePointOptionsHaveNoClientIdOrNoEntries(bool hasClientId)
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        MicrosoftIdentityApplicationOptions options = hasClientId
            ? new() { ClientId = ClientId, ClientCredentials = null }
            : new() { ClientCredentials = [Credential("certificate")] };

        Assert.Null(await Provider(acquirer, logger, options).GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task SharePointCredentialKind_IsUnknownWithoutTheOptions_AndIsTheFirstEntryBeforeTheCheckRuns()
    {
        Acquirer acquirer = new();

        Assert.Null(await new BotTokenProvider(acquirer.Header.Object).GetSharePointCredentialKindAsync());
        Assert.Equal("certificate", await Provider(acquirer, new RecordingLogger(), SharePointOptions("certificate,fic")).GetSharePointCredentialKindAsync());
        Assert.Empty(acquirer.Requests);
    }

    /// <summary>
    /// The download warning names the SharePoint credential and why it failed. Entries marked to skip are passed over, and the reason names a setting only
    /// for a certificate that didn't load. Without the options, as when the provider is built outside the SDK's registration, it names the section.
    /// </summary>
    [Theory]
    [InlineData("no options", "the credentials in AzureAd:ClientCredentials", "the file not-a-real-certificate.pfx doesn't exist")]
    [InlineData("skipped certificate,certificate", "the certificate from AzureAd:ClientCredentials:0",
        "Couldn't load the certificate from AzureAd:ClientCredentials:1: the file not-a-real-certificate.pfx doesn't exist")]
    [InlineData("skipped certificate", "the certificate from AzureAd:ClientCredentials:0", "the file not-a-real-certificate.pfx doesn't exist")]
    [InlineData("fic", "a federated identity credential through the managed identity not-a-real-identity", "the file not-a-real-certificate.pfx doesn't exist")]
    public async Task Download_WarnsWithTheCredentialAndTheReason_WhenNoCredentialLoads(string sharePoint, string credential, string reason)
    {
        Acquirer acquirer = new();
        acquirer.Respond = _ => Fail("does not load");
        RecordingLogger logger = new();
        BotTokenProvider provider = sharePoint == "no options"
            ? new(acquirer.Header.Object, "AzureAd") { Logger = logger }
            : Provider(acquirer, logger, OptionsWith(Entries(sharePoint)));

        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));

        Assert.Equal([L9(credential, reason)], Logged(logger));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"error_description":1}""")]
    [InlineData("""{"error_description":""}""")]
    [InlineData("{")]
    public void MessageOf_KeepsMsalsMessage_WhenTheResponseHasNoDescription(string body)
    {
        Microsoft.Identity.Client.MsalServiceException exception = new("invalid_client", "not-a-real-message") { ResponseBody = body };

        Assert.Equal("not-a-real-message", BotTokenProvider.MessageOf(exception));
    }

    [Fact]
    public async Task GetAppTokenAsync_StillReturnsTheToken_WhenItsWarningCannotBeLogged()
    {
        Acquirer acquirer = new(SecretIssuedToken);
        BotTokenProvider provider = new(acquirer.Header.Object, "AzureAd") { Logger = new ThrowingLogger() };

        Assert.Equal(SecretIssuedToken, await provider.GetAppTokenAsync(SharePointScope, FileTenant));
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("not-a-real-failure");
    }
}
