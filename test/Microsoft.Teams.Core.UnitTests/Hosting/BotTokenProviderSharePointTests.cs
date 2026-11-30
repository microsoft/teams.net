// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Core.Hosting;
using Moq;
using IMsalHttpClientFactory = Microsoft.Identity.Client.IMsalHttpClientFactory;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

/// <summary>
/// <see cref="BotTokenProvider.GetSharePointTokenAsync"/> and the <c>{SectionName}.SharePoint</c> options it uses.
/// <para>SharePoint doesn't support tokens issued for a client secret for file downloads. These tests cover each mix of credentials a bot can have, and check that
/// the file download helpers get SharePoint tokens from the certificate, federated identity credential or managed identity, while
/// <see cref="BotTokenProvider.GetAppTokenAsync"/> keeps returning what the release returns.</para>
/// </summary>
public partial class BotTokenProviderSharePointTests
{
    private const string ClientId = "6c2b8a1e-3f4d-4b7a-9e1c-2d5f8a7b6c01";
    private const string HomeTenant = "0d9f3a2b-1c4e-4f6a-8b7d-5e2c1a9f3b02";
    private const string FileTenant = "7a4e2c1d-9b3f-4d6a-8e5c-1f2b3a4c5d03";
    private const string SharePointScope = "https://contoso.sharepoint.com/.default";
    private const string BotScope = "https://api.botframework.com/.default";
    private const string GraphScope = "https://graph.microsoft.com/.default";
    private const string JwtHeader = "{\"alg\":\"none\",\"typ\":\"JWT\"}";

    /// <summary>A token as Entra issues it for a client secret: <c>appidacr</c> is "1".</summary>
    private static readonly string SecretIssuedToken = Jwt("{\"appidacr\":\"1\",\"aud\":\"https://contoso.sharepoint.com\"}");

    /// <summary>A token as Entra issues it for a certificate or client assertion: <c>appidacr</c> is "2".</summary>
    private static readonly string CertificateIssuedToken = Jwt("{\"appidacr\":\"2\",\"aud\":\"https://contoso.sharepoint.com\"}");

    private static string Jwt(string claimsJson) => Base64Url(JwtHeader) + "." + Base64Url(claimsJson) + ".";

    private static string Base64Url(string value) => Base64Url(Encoding.UTF8.GetBytes(value));

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        string base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '='));
    }

    private const string Fix = "add a certificate, a federated identity credential or a managed identity (SourceType SignedAssertionFromManagedIdentity) to AzureAd:ClientCredentials, after the client secret";
    private const string LegacyFix = "move the Teams settings to the AzureAd section, then " + Fix;

    private static string FixFor(string section, bool legacy = false)
    {
        string fix = $"add a certificate, a federated identity credential or a managed identity (SourceType SignedAssertionFromManagedIdentity) to {section}:ClientCredentials, after the client secret";
        return legacy ? $"move the Teams settings to the {section} section, then {fix}" : fix;
    }

    // The log lines, as the spec words them for all three SDKs.
    private static (LogLevel, int, string) L1(string credential) => (LogLevel.Debug, 64, $"Using {credential} for the bot's tokens.");

    private static (LogLevel, int, string) L2(string credential) => (LogLevel.Debug, 65, $"Using {credential} for file downloads.");

    private static (LogLevel, int, string) L3(string fix) => (LogLevel.Warning, 66,
        $"There's no credential for file downloads, because SharePoint doesn't support tokens issued for a client secret for file downloads. Only pre-authorized download URLs are fetched, and other downloads fail. To fix this, {fix}.");

    private static (LogLevel, int, string) L4(string setting, string reason, string section = "AzureAd") => (LogLevel.Error, 67,
        $"Couldn't load the certificate from {setting}: {reason}. Microsoft.Identity.Web skips it and uses the next credential in {section}:ClientCredentials, if there is one.");

    private static (LogLevel, int, string) L5() => (LogLevel.Warning, 68,
        "GetAppTokenAsync returned a token issued for a client secret for a SharePoint scope. SharePoint doesn't support tokens issued for a client secret for file downloads. To download a file, use the file helpers on context.Files, which get the SharePoint token with a certificate, a federated identity credential or a managed identity.");

    private static (LogLevel, int, string) L9(string credential, string reason) => (LogLevel.Warning, 63,
        $"A file download couldn't get a SharePoint token with {credential}. Without one, only pre-authorized download URLs are fetched, and other downloads fail: {reason}");

    private static (LogLevel, int, string)[] Logged(RecordingLogger logger) => [.. logger.Entries.Select(e => (e.Level, e.EventId, e.Message))];

    private sealed record LogEntry(LogLevel Level, int EventId, string Message, Exception? Exception);

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add(new LogEntry(logLevel, eventId.Id, formatter(state, exception), exception));
            }
        }
    }

    /// <summary>Hands out the <see cref="RecordingLogger"/> for <see cref="BotTokenProvider"/> only, so other logs stay out of the way, or for every category.</summary>
    private sealed class RecordingLoggerProvider(RecordingLogger logger, bool allCategories = false) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
            => allCategories || categoryName == typeof(BotTokenProvider).FullName ? logger : NullLogger.Instance;

        public void Dispose()
        {
        }
    }

    private sealed class FakeOptionsMonitor<T>(Dictionary<string, T> named) : IOptionsMonitor<T> where T : class, new()
    {
        public T CurrentValue => Get(string.Empty);

        public T Get(string? name) => named.TryGetValue(name ?? string.Empty, out T? value) ? value : new T();

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>
    /// A fake <see cref="IAuthorizationHeaderProvider"/> that records each app token request and returns the given tokens in turn, repeating the last.
    /// <see cref="Respond"/> can answer a request instead, or throw. Any other call, such as an agentic token request, fails the test.
    /// </summary>
    private sealed class Acquirer
    {
        private readonly Queue<string> _tokens;
        private readonly string _last;
        private readonly List<string> _scopes = [];
        private readonly List<AcquireTokenOptions> _requests = [];

        public Acquirer(params string[] tokens)
        {
            _tokens = new Queue<string>(tokens);
            _last = tokens.Length > 0 ? tokens[^1] : CertificateIssuedToken;

            Header
                .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string scope, AuthorizationHeaderProviderOptions options, CancellationToken _) =>
                {
                    lock (_requests)
                    {
                        _scopes.Add(scope);
                        _requests.Add(options.AcquireTokenOptions);
                    }

                    string? token = Respond?.Invoke(options.AcquireTokenOptions);

                    if (token is null)
                    {
                        lock (_requests)
                        {
                            token = _tokens.Count > 0 ? _tokens.Dequeue() : _last;
                        }
                    }

                    return Task.FromResult("Bearer " + token);
                });
        }

        public Mock<IAuthorizationHeaderProvider> Header { get; } = new(MockBehavior.Strict);

        /// <summary>Answers a request with a token, or <c>null</c> to take the next of the given tokens.</summary>
        public Func<AcquireTokenOptions, string?>? Respond { get; set; }

        public IReadOnlyList<string> Scopes
        {
            get
            {
                lock (_requests)
                {
                    return [.. _scopes];
                }
            }
        }

        public IReadOnlyList<AcquireTokenOptions> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }
    }

    private static CredentialDescription Credential(string kind) => kind switch
    {
        "secret" => new() { SourceType = CredentialSource.ClientSecret, ClientSecret = "not-a-real-secret" },
        "certificate" => new() { SourceType = CredentialSource.Path, CertificateDiskPath = "not-a-real-certificate.pfx" },
        "fic" => new() { SourceType = CredentialSource.SignedAssertionFromManagedIdentity, ManagedIdentityClientId = "not-a-real-identity" },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Splits a comma-separated list of credential kinds: "secret", "certificate" or "fic".</summary>
    private static string[] Kinds(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static CredentialType TypeOf(string kind) => Credential(kind).CredentialType;

    private static MicrosoftIdentityApplicationOptions SharePointOptions(string credentials) => new()
    {
        ClientId = ClientId,
        TenantId = HomeTenant,
        Instance = "https://login.microsoftonline.com/",
        ClientCredentials = Kinds(credentials).Select(Credential).ToList(),
    };

    /// <summary>
    /// A provider with fake options. Only the SharePoint options are set unless <paramref name="main"/> is given, as in the tests written
    /// before <see cref="BotTokenProvider.GetAppTokenAsync"/> read the bot's own options.
    /// </summary>
    private static BotTokenProvider Provider(
        Acquirer acquirer,
        RecordingLogger logger,
        MicrosoftIdentityApplicationOptions sharePointOptions,
        string section = "AzureAd",
        ManagedIdentityOptions? managedIdentity = null,
        MicrosoftIdentityApplicationOptions? main = null,
        ManagedIdentityOptions? mainManagedIdentity = null)
    {
        Dictionary<string, ManagedIdentityOptions> managedIdentities = [];

        if (managedIdentity is not null)
        {
            managedIdentities[section + ".SharePoint"] = managedIdentity;
        }

        if (mainManagedIdentity is not null)
        {
            managedIdentities[section] = mainManagedIdentity;
        }

        return new(acquirer.Header.Object, section, managedIdentities.Count == 0 ? null : new FakeOptionsMonitor<ManagedIdentityOptions>(managedIdentities))
        {
            ApplicationOptions = new FakeOptionsMonitor<MicrosoftIdentityApplicationOptions>(main is null
                ? new() { [section + ".SharePoint"] = sharePointOptions }
                : new() { [section + ".SharePoint"] = sharePointOptions, [section] = main }),
            Logger = logger,
        };
    }

    /// <summary>A bot configuration section with the given credentials, in the shape a bot's appsettings.json has.</summary>
    private static Dictionary<string, string?> Section(string section, string credentials)
    {
        Dictionary<string, string?> config = new()
        {
            [$"{section}:ClientId"] = ClientId,
            [$"{section}:TenantId"] = HomeTenant,
        };

        string[] kinds = Kinds(credentials);

        for (int i = 0; i < kinds.Length; i++)
        {
            string prefix = $"{section}:ClientCredentials:{i}";
            CredentialDescription credential = Credential(kinds[i]);
            config[$"{prefix}:SourceType"] = credential.SourceType.ToString();

            switch (kinds[i])
            {
                case "secret":
                    config[$"{prefix}:ClientSecret"] = credential.ClientSecret;
                    break;
                case "certificate":
                    config[$"{prefix}:CertificateDiskPath"] = credential.CertificateDiskPath;
                    break;
                case "fic":
                    config[$"{prefix}:ManagedIdentityClientId"] = credential.ManagedIdentityClientId;
                    break;
            }
        }

        return config;
    }

    private static Dictionary<string, string?> LegacyTeamsSection() => new()
    {
        ["Teams:ClientId"] = ClientId,
        ["Teams:ClientSecret"] = "not-a-real-secret",
        ["Teams:TenantId"] = HomeTenant,
    };

    private static ServiceProvider Services(
        Dictionary<string, string?> config,
        Action<IServiceCollection> register,
        RecordingLogger? logger = null,
        IAuthorizationHeaderProvider? header = null,
        bool allCategories = false)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);

            if (logger is not null)
            {
                builder.AddProvider(new RecordingLoggerProvider(logger, allCategories));
            }
        });

        register(services);

        if (header is not null)
        {
            services.AddSingleton(header);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>Starts the hosted services, as the host does when the app starts.</summary>
    private static async Task StartAsync(IServiceProvider services)
    {
        foreach (IHostedService hostedService in services.GetServices<IHostedService>())
        {
            await hostedService.StartAsync(CancellationToken.None);
        }
    }

    // ── Registration: the {SectionName}.SharePoint options ──

    [Theory]
    [InlineData("secret,certificate", "certificate")]
    [InlineData("certificate,secret", "certificate")]
    [InlineData("secret,fic", "fic")]
    [InlineData("secret,certificate,fic", "certificate,fic")]
    [InlineData("certificate", "certificate")]
    [InlineData("fic", "fic")]
    [InlineData("secret", "")]
    public void BindsTheSharePointOptions_WithoutTheClientSecrets(string configured, string expected)
    {
        using ServiceProvider services = Services(Section("AzureAd", configured), s => s.AddBotApplication());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        MicrosoftIdentityApplicationOptions main = monitor.Get("AzureAd");
        MicrosoftIdentityApplicationOptions sharePoint = monitor.Get("AzureAd.SharePoint");

        // The bot's own options keep every credential, so its other tokens are unaffected.
        Assert.Equal(Kinds(configured).Select(TypeOf), (main.ClientCredentials ?? []).Select(c => c.CredentialType));
        Assert.Equal(Kinds(expected).Select(TypeOf), (sharePoint.ClientCredentials ?? []).Select(c => c.CredentialType));

        Assert.Equal(ClientId, sharePoint.ClientId);
        Assert.Equal(HomeTenant, sharePoint.TenantId);
        Assert.Equal(main.Instance, sharePoint.Instance);
        Assert.Equal(main.Authority, sharePoint.Authority);
    }

    [Fact]
    public void BindsTheSharePointOptions_LikeTheBotsOwn_WhenTheSectionHasNoTenantOrInstance()
    {
        Dictionary<string, string?> config = Section("AzureAd", "certificate");
        config.Remove("AzureAd:TenantId");

        using ServiceProvider services = Services(config, s => s.AddBotApplication());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        MicrosoftIdentityApplicationOptions main = monitor.Get("AzureAd");
        MicrosoftIdentityApplicationOptions sharePoint = monitor.Get("AzureAd.SharePoint");

        Assert.True(string.IsNullOrEmpty(sharePoint.TenantId));
        Assert.Equal(main.Instance, sharePoint.Instance);
        Assert.Equal(main.Authority, sharePoint.Authority);
        Assert.Equal(TypeOf("certificate"), Assert.Single(sharePoint.ClientCredentials!).CredentialType);
    }

    [Fact]
    public void BindsTheSharePointOptions_WithoutTheSecret_FromTheLegacyTeamsSection()
    {
        using ServiceProvider services = Services(LegacyTeamsSection(), s => s.AddBotApplication());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        Assert.Equal(CredentialType.Secret, Assert.Single(monitor.Get("AzureAd").ClientCredentials!).CredentialType);

        MicrosoftIdentityApplicationOptions sharePoint = monitor.Get("AzureAd.SharePoint");
        Assert.Equal(ClientId, sharePoint.ClientId);
        Assert.Empty(sharePoint.ClientCredentials ?? []);
        Assert.Null(services.GetRequiredService<IOptionsMonitor<ManagedIdentityOptions>>().Get("AzureAd.SharePoint").UserAssignedClientId);
    }

    [Fact]
    public void GivesTheSharePointOptionsTheManagedIdentity_WhenTheBotHasNoClientCredentials()
    {
        using ServiceProvider services = Services(Section("AzureAd", ""), s => s.AddBotApplication());
        IOptionsMonitor<ManagedIdentityOptions> monitor = services.GetRequiredService<IOptionsMonitor<ManagedIdentityOptions>>();

        Assert.Equal(ClientId, monitor.Get("AzureAd").UserAssignedClientId);
        Assert.Equal(ClientId, monitor.Get("AzureAd.SharePoint").UserAssignedClientId);
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("secret,certificate")]
    [InlineData("fic")]
    public void GivesTheSharePointOptionsNoManagedIdentity_WhenTheBotHasClientCredentials(string configured)
    {
        using ServiceProvider services = Services(Section("AzureAd", configured), s => s.AddBotApplication());

        Assert.Null(services.GetRequiredService<IOptionsMonitor<ManagedIdentityOptions>>().Get("AzureAd.SharePoint").UserAssignedClientId);
    }

    [Fact]
    public void BindsTheSharePointOptions_UnderACustomSectionName()
    {
        using ServiceProvider services = Services(Section("CustomBot", "secret,certificate"), s => s.AddBotApplication("CustomBot"));
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        Assert.Equal(CredentialType.Certificate, Assert.Single(monitor.Get("CustomBot.SharePoint").ClientCredentials!).CredentialType);
        Assert.True(string.IsNullOrEmpty(monitor.Get("AzureAd.SharePoint").ClientId));
    }

    /// <summary>Each registration method binds the section again, and binding appends to the credential list. None of the copies may bring a secret back.</summary>
    [Fact]
    public void KeepsTheSecretsOut_WhenSeveralRegistrationsBindTheSameSection()
    {
        using ServiceProvider services = Services(
            Section("AzureAd", "secret,certificate"),
            s => s.AddConversationClient().AddUserTokenClient().AddBotApplication());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        IEnumerable<CredentialDescription> sharePoint = monitor.Get("AzureAd.SharePoint").ClientCredentials ?? [];
        Assert.NotEmpty(sharePoint);
        Assert.All(sharePoint, c => Assert.Equal(CredentialType.Certificate, c.CredentialType));
        Assert.Contains(monitor.Get("AzureAd").ClientCredentials ?? [], c => c.CredentialType == CredentialType.Secret);
    }

    /// <summary>Every copy of a certificate that can't be used is skipped in the SharePoint options, and only there.</summary>
    [Fact]
    public async Task SkipsEachCopyOfACertificateThatCannotBeUsed_OnlyInTheSharePointOptions()
    {
        using BotSettings settings = BotSettings.With("secret,ec-pfx,pem");
        using ServiceProvider services = Services(settings.Config, s => s.AddConversationClient().AddUserTokenClient().AddBotApplication());
        IOptionsMonitor<MicrosoftIdentityApplicationOptions> monitor = services.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>();

        await StartAsync(services);

        CredentialDescription[] sharePoint = [.. monitor.Get("AzureAd.SharePoint").ClientCredentials ?? []];
        string ecPath = settings.PathOf(1);
        Assert.True(sharePoint.Count(c => c.CertificateDiskPath == ecPath) > 1);
        Assert.All(sharePoint, c => Assert.Equal(c.CertificateDiskPath == ecPath, c.Skip));
        Assert.All(monitor.Get("AzureAd").ClientCredentials ?? [], c => Assert.False(c.Skip));
    }

    // ── The registered provider: real options and logging, fake token acquisition ──

    /// <summary>The host never started, so the first request runs the startup check, and its lines are the only ones logged.</summary>
    [Theory]
    [InlineData("secret,certificate", "a client secret", null)]
    [InlineData("secret,fic", "a client secret", "a federated identity credential through the managed identity not-a-real-identity")]
    [InlineData("", $"the managed identity {ClientId}", $"the managed identity {ClientId}")]
    public async Task TheRegisteredProvider_AcquiresWithTheSharePointOptions(string configured, string botCredential, string? sharePointCredential)
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        using ServiceProvider services = Services(Section("AzureAd", configured), s => s.AddBotApplication(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(2, acquirer.Requests.Count);
        AcquireTokenOptions request = acquirer.Requests[0];
        Assert.Equal("AzureAd.SharePoint", request.AuthenticationOptionsName);
        Assert.Equal(FileTenant, request.Tenant);
        Assert.Equal(configured.Length == 0 ? ClientId : null, request.ManagedIdentity?.UserAssignedClientId);

        // The certificate in this configuration is a path to a file that isn't there. Its error is the only line about the download credential.
        (LogLevel, int, string)[] expected = sharePointCredential is null
            ? [L4("AzureAd:ClientCredentials:1", "the file not-a-real-certificate.pfx doesn't exist"), L1(botCredential)]
            : [L1(botCredential), L2(sharePointCredential)];
        Assert.Equal(expected, Logged(logger));
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("legacy")]
    public async Task TheRegisteredProvider_ReturnsNull_AndWarnsOnce_WhenTheBotOnlyHasASecret(string shape)
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        Dictionary<string, string?> config = shape == "legacy" ? LegacyTeamsSection() : Section("AzureAd", "secret");
        using ServiceProvider services = Services(config, s => s.AddBotApplication(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Equal([L1("a client secret"), L3(shape == "legacy" ? LegacyFix : Fix)], Logged(logger));
    }

    [Fact]
    public async Task TheRegisteredProvider_ReturnsNull_WithoutLogging_WhenTheBotHasNoCredentials()
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        using ServiceProvider services = Services(new Dictionary<string, string?>(), s => s.AddConversationClient(), logger, acquirer.Header.Object);
        BotTokenProvider provider = services.GetRequiredKeyedService<BotTokenProvider>("AzureAd");

        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Empty(logger.Entries);
    }

    // ── The provider: which options, tenant and credential it acquires with ──

    [Theory]
    [InlineData("AzureAd")]
    [InlineData("CustomBot")]
    public async Task AcquiresWithTheSharePointOptions_InTheGivenTenant(string section)
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        BotTokenProvider provider = Provider(acquirer, new RecordingLogger(), SharePointOptions("certificate"), section);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(SharePointScope, Assert.Single(acquirer.Scopes));
        AcquireTokenOptions request = Assert.Single(acquirer.Requests);
        Assert.Equal(section + ".SharePoint", request.AuthenticationOptionsName);
        Assert.Equal(FileTenant, request.Tenant);
        Assert.False(request.ForceRefresh);
        Assert.Null(request.ManagedIdentity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task LeavesTheConfiguredTenantAlone_WhenNoTenantIsGiven(string? tenantId)
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        BotTokenProvider provider = Provider(acquirer, new RecordingLogger(), SharePointOptions("certificate"));

        await provider.GetSharePointTokenAsync(SharePointScope, tenantId);

        Assert.Null(Assert.Single(acquirer.Requests).Tenant);
    }

    [Fact]
    public async Task AcquiresWithTheManagedIdentity_WhenTheSharePointOptionsHaveOne()
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        ManagedIdentityOptions managedIdentity = new() { UserAssignedClientId = ClientId };
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(""), managedIdentity: managedIdentity);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Same(managedIdentity, Assert.Single(acquirer.Requests).ManagedIdentity);
        Assert.Empty(logger.Entries);
    }

    /// <summary>Which credential is used is logged by the startup check, not on each request.</summary>
    [Theory]
    [InlineData("certificate")]
    [InlineData("fic")]
    [InlineData("certificate,fic,certificate")]
    public async Task LogsNothing_WhenBuiltWithoutTheStartupCheck(string configured)
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(configured));

        await provider.GetSharePointTokenAsync(SharePointScope, FileTenant);
        await provider.GetSharePointTokenAsync(SharePointScope, FileTenant);

        Assert.Equal(2, acquirer.Requests.Count);
        Assert.Empty(logger.Entries);
    }

    /// <summary>
    /// Registration leaves secrets out of the SharePoint options, but options configured some other way can still have only a secret.
    /// The startup check says so. Each request returns no token, silently.
    /// </summary>
    [Theory]
    [InlineData("AzureAd", "")]
    [InlineData("AzureAd", "secret")]
    [InlineData("CustomBot", "secret,secret")]
    public async Task ReturnsNull_WithoutAcquiringOrLogging_WhenThereIsNoCredentialSharePointAccepts(string section, string configured)
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions(configured), section);

        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReturnsNull_WithoutAcquiringOrLogging_WhenTheBotHasNoClientId()
    {
        Acquirer acquirer = new();
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, new MicrosoftIdentityApplicationOptions());

        Assert.Null(await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Empty(acquirer.Requests);
        Assert.Empty(logger.Entries);
    }

    /// <summary>Microsoft.Identity.Web marks a certificate it could not load as skipped. The request still goes ahead, so the caller sees the load error rather than "no certificate".</summary>
    [Fact]
    public async Task StillAcquires_WhenTheCertificateIsMarkedSkipped()
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        RecordingLogger logger = new();
        MicrosoftIdentityApplicationOptions options = SharePointOptions("certificate");
        options.ClientCredentials!.Single().Skip = true;
        BotTokenProvider provider = Provider(acquirer, logger, options);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Single(acquirer.Requests);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Acquires_WhenBuiltOutsideTheSdkRegistration()
    {
        Acquirer acquirer = new(CertificateIssuedToken);
        BotTokenProvider provider = new(acquirer.Header.Object);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal("AzureAd.SharePoint", Assert.Single(acquirer.Requests).AuthenticationOptionsName);
    }

    // ── The provider: tokens issued for a client secret ──

    [Fact]
    public async Task SkipsTheTokenCache_WhenItReturnsATokenIssuedForASecret()
    {
        Acquirer acquirer = new(SecretIssuedToken, CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"));

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(new[] { false, true }, acquirer.Requests.Select(r => r.ForceRefresh));
        Assert.All(acquirer.Requests, r => Assert.Equal(("AzureAd.SharePoint", FileTenant), (r.AuthenticationOptionsName, r.Tenant)));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Throws_AndSendsNoToken_WhenTheSharePointOptionsKeepIssuingForASecret()
    {
        Acquirer acquirer = new(SecretIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"));

        await Assert.ThrowsAsync<SharePointClientSecretTokenException>(() => provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<SharePointClientSecretTokenException>(() => provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(new[] { false, true, false, true }, acquirer.Requests.Select(r => r.ForceRefresh));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData("certificate")]
    [InlineData("opaque")]
    public async Task KeepsTheFirstToken_WhenItIsNotIssuedForASecret(string kind)
    {
        string token = kind == "certificate" ? CertificateIssuedToken : "opaque-token";
        Acquirer acquirer = new(token);
        BotTokenProvider provider = Provider(acquirer, new RecordingLogger(), SharePointOptions("certificate"));

        Assert.Equal(token, await provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Single(acquirer.Requests);
    }

    [Theory]
    [InlineData("{\"appidacr\":\"1\"}", true)]
    [InlineData("{\"appidacr\":\"2\"}", false)]
    [InlineData("{\"appidacr\":\"0\"}", false)]
    [InlineData("{\"azpacr\":\"1\"}", true)]
    [InlineData("{\"azpacr\":\"2\"}", false)]
    [InlineData("{\"azpacr\":\"0\"}", false)]
    [InlineData("{\"aud\":\"https://contoso.sharepoint.com\"}", false)]
    public void ReadsHowAJwtWasIssued(string claims, bool issuedForSecret)
        => Assert.Equal(issuedForSecret, BotTokenProvider.IsIssuedForClientSecret(Jwt(claims)));

    [Theory]
    [InlineData("opaque-token")]
    [InlineData("a.b.c")]
    [InlineData("")]
    public void TreatsATokenThatIsNotAJwtAsNotIssuedForASecret(string token)
        => Assert.False(BotTokenProvider.IsIssuedForClientSecret(token));

    // ── On the wire: helpers ──

    private sealed record TokenRequest(string Tenant, IReadOnlyDictionary<string, string> Form)
    {
        public bool UsedSecret => Form.ContainsKey("client_secret");
    }

    /// <summary>
    /// Stands in for Entra ID behind MSAL. Each token it issues says how it was asked for: <c>appidacr</c> is "1" when the request
    /// carried a client secret and "2" when it carried a client assertion, as Entra's own tokens do.
    /// </summary>
    private sealed class FakeEntra : HttpMessageHandler, IMsalHttpClientFactory
    {
        /// <summary>The description in Entra's answer when the certificate that signed the client assertion isn't registered on the app.</summary>
        public const string CertificateNotRegisteredDescription =
            "AADSTS700027: The certificate with identifier used to sign the client assertion is not registered on application. "
            + "Trace ID: 5b1c7e2a-0d3f-4e8b-9a6c-1f2e3d4c5b06 Correlation ID: 8e4d2c1b-7a6f-4b3e-9d5c-0a1b2c3d4e07 Timestamp: 2025-01-01 00:00:00Z";

        /// <summary>Entra's answer when the certificate that signed the client assertion isn't registered on the app.</summary>
        private static readonly Dictionary<string, object> CertificateNotRegistered = new()
        {
            ["error"] = "invalid_client",
            ["error_description"] = CertificateNotRegisteredDescription,
            ["error_codes"] = new[] { 700027 },
            ["timestamp"] = "2025-01-01 00:00:00Z",
            ["trace_id"] = "5b1c7e2a-0d3f-4e8b-9a6c-1f2e3d4c5b06",
            ["correlation_id"] = "8e4d2c1b-7a6f-4b3e-9d5c-0a1b2c3d4e07",
        };

        private readonly List<TokenRequest> _tokenRequests = [];
        private readonly List<string> _otherRequests = [];

        public IReadOnlyList<TokenRequest> TokenRequests
        {
            get
            {
                lock (_tokenRequests)
                {
                    return [.. _tokenRequests];
                }
            }
        }

        /// <summary>Anything other than a token request, such as instance discovery. Kept to explain a failure, not asserted on.</summary>
        public IReadOnlyList<string> OtherRequests
        {
            get
            {
                lock (_otherRequests)
                {
                    return [.. _otherRequests];
                }
            }
        }

        /// <summary>Picks the token requests to answer with Entra's error for a certificate that isn't registered on the app, or has expired.</summary>
        public Func<TokenRequest, bool>? Fail { get; set; }

        public HttpClient GetHttpClient() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;

            if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                TokenRequest tokenRequest = new(uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[0], ParseForm(body));
                int issued;

                lock (_tokenRequests)
                {
                    _tokenRequests.Add(tokenRequest);
                    issued = _tokenRequests.Count;
                }

                if (Fail?.Invoke(tokenRequest) == true)
                {
                    return Json(CertificateNotRegistered, HttpStatusCode.Unauthorized);
                }

                string claims = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["appidacr"] = tokenRequest.UsedSecret ? "1" : "2",
                    ["tid"] = tokenRequest.Tenant,
                    ["n"] = issued,
                });

                Dictionary<string, object> answer = new()
                {
                    ["token_type"] = "Bearer",
                    ["expires_in"] = 3599,
                    ["ext_expires_in"] = 3599,
                    ["access_token"] = Jwt(claims),
                };

                // A token for a user names the user, as Entra's does, and MSAL keeps it under that name.
                if (tokenRequest.Form.TryGetValue("grant_type", out string? grantType) && grantType == "user_fic")
                {
                    string user = tokenRequest.Form["user_id"];

                    answer["client_info"] = Base64Url(JsonSerializer.Serialize(new Dictionary<string, string> { ["uid"] = user, ["utid"] = tokenRequest.Tenant }));
                    answer["id_token"] = Jwt(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["ver"] = "2.0",
                        ["iss"] = $"https://login.microsoftonline.com/{tokenRequest.Tenant}/v2.0",
                        ["aud"] = tokenRequest.Form["client_id"],
                        ["oid"] = user,
                        ["sub"] = user,
                        ["tid"] = tokenRequest.Tenant,
                        ["preferred_username"] = "not-a-real-user@contoso.com",
                    }));
                }

                return Json(answer);
            }

            lock (_otherRequests)
            {
                _otherRequests.Add(request.Method + " " + uri.GetLeftPart(UriPartial.Path));
            }

            return uri.AbsolutePath.EndsWith("/discovery/instance", StringComparison.Ordinal)
                ? Json(InstanceDiscovery(uri))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static Dictionary<string, object> InstanceDiscovery(Uri uri) => new()
        {
            ["tenant_discovery_endpoint"] = $"https://{uri.Host}/common/v2.0/.well-known/openid-configuration",
            ["api-version"] = "1.1",
            ["metadata"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["preferred_network"] = "login.microsoftonline.com",
                    ["preferred_cache"] = "login.windows.net",
                    ["aliases"] = new[] { "login.microsoftonline.com", "login.windows.net", "login.microsoft.com", "sts.windows.net" },
                },
            },
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

        private static Dictionary<string, string> ParseForm(string body)
        {
            Dictionary<string, string> form = new(StringComparer.Ordinal);

            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                form[Decode(equals < 0 ? pair : pair[..equals])] = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
            }

            return form;

            static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
        }
    }
}
