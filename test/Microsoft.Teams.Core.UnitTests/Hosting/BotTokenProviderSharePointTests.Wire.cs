// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Core.Hosting;
using Moq;
using IMsalHttpClientFactory = Microsoft.Identity.Client.IMsalHttpClientFactory;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── On the wire: real credentials, Microsoft.Identity.Web and MSAL, with a fake Entra ID ──

    /// <summary>
    /// A bot's configuration section with credentials made for the test. Each entry is one of the kinds <see cref="With"/> takes.
    /// Certificates are made when the test runs, and files go in a temp folder deleted with the settings.
    /// </summary>
    private sealed class BotSettings : IDisposable
    {
        public const string Secret = "not-a-real-secret";
        public const string Password = "not-a-real-password";
        public const string WrongPassword = "not-the-real-password";

        private readonly TestFolder _folder = new();
        private readonly List<TestCertificate> _owned = [];
        private readonly Dictionary<int, TestCertificate> _certificates = new();
        private readonly Dictionary<int, TestCertificate> _authorities = new();
        private readonly Dictionary<int, string> _paths = new();
        private readonly Dictionary<int, string> _missing = new();
        private readonly string[] _kinds;

        private BotSettings(string section, string[] kinds)
        {
            Section = section;
            _kinds = kinds;
        }

        public string Section { get; }

        public Dictionary<string, string?> Config { get; } = new();

        /// <summary>The signed assertion in an <c>assertion-file</c> entry, as a workload identity token file has it.</summary>
        public string Assertion { get; } = Jwt(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["aud"] = "api://AzureADTokenExchange",
            ["iss"] = "https://zz-teams-sdk.invalid/",
            ["sub"] = "zz-teams-sdk-test",
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        }));

        /// <summary>
        /// Settings with the given comma-separated credential kinds, in order:
        /// <list type="bullet">
        /// <item><c>secret</c>, <c>fic</c> (through a user-assigned managed identity), <c>system-fic</c>, <c>custom</c> (a custom signed assertion provider), <c>assertion-file</c>;</item>
        /// <item><c>certificate</c> (a base64 PFX), <c>wrong-password-certificate</c>, <c>bad-base64</c>;</item>
        /// <item><c>pem</c>, <c>encrypted-pem</c>, <c>encrypted-pem-without-password</c>, <c>wrong-password-pem</c>, <c>chain-pem</c> (a certificate with its authority after it),
        /// and <c>missing-pem</c> (a path to a file <see cref="WriteMissingFiles"/> writes later).</item>
        /// </list>
        /// </summary>
        public static BotSettings With(string kinds, string section = "AzureAd", bool sendX5C = false)
        {
            BotSettings settings = new(section, Kinds(kinds));
            settings.Config[$"{section}:ClientId"] = ClientId;
            settings.Config[$"{section}:TenantId"] = HomeTenant;
            settings.Config[$"{section}:Instance"] = "https://login.microsoftonline.com/";

            if (sendX5C)
            {
                settings.Config[$"{section}:SendX5C"] = "true";
            }

            for (int i = 0; i < settings._kinds.Length; i++)
            {
                settings.Add(i, settings._kinds[i]);
            }

            return settings;
        }

        public string KindOf(int entry) => _kinds[entry];

        public X509Certificate2 Certificate(int entry) => _certificates[entry].Certificate;

        public X509Certificate2 Authority(int entry) => _authorities[entry].Certificate;

        public string PathOf(int entry) => _paths[entry];

        /// <summary>Write the files of the <c>missing-pem</c> entries.</summary>
        public void WriteMissingFiles()
        {
            foreach ((int entry, string pem) in _missing)
            {
                File.WriteAllText(_paths[entry], pem);
            }
        }

        /// <summary>Put in the thumbprint of entry N's certificate for <c>{tN}</c> and the path of its file for <c>{pN}</c>.</summary>
        public string Fill(string template)
        {
            foreach ((int entry, TestCertificate certificate) in _certificates)
            {
                template = template.Replace($"{{t{entry}}}", certificate.Certificate.GetCertHashString(), StringComparison.Ordinal);
            }

            foreach ((int entry, string path) in _paths)
            {
                template = template.Replace($"{{p{entry}}}", path, StringComparison.Ordinal);
            }

            return template;
        }

        public void Dispose()
        {
            foreach (TestCertificate certificate in _owned)
            {
                certificate.Dispose();
            }

            _folder.Dispose();
        }

        private void Add(int entry, string kind)
        {
            string prefix = $"{Section}:ClientCredentials:{entry}";

            switch (kind)
            {
                case "secret":
                    Set("SourceType", "ClientSecret");
                    Set("ClientSecret", Secret);
                    break;
                case "fic":
                    Set("SourceType", "SignedAssertionFromManagedIdentity");
                    Set("ManagedIdentityClientId", "not-a-real-identity");
                    break;
                case "system-fic":
                    Set("SourceType", "SignedAssertionFromManagedIdentity");
                    break;
                case "custom":
                    Set("SourceType", "CustomSignedAssertion");
                    Set("CustomSignedAssertionProviderName", "NotARealProvider");
                    break;
                case "assertion-file":
                    Set("SourceType", "SignedAssertionFilePath");
                    Set("SignedAssertionFileDiskPath", _folder.Write($"assertion{entry}.jwt", Assertion));
                    break;
                case "certificate":
                    Set("SourceType", "Base64Encoded");
                    Set("Base64EncodedValue", Convert.ToBase64String(NewCertificate(entry).Pfx(null)));
                    break;
                case "wrong-password-certificate":
                    Set("SourceType", "Base64Encoded");
                    Set("Base64EncodedValue", Convert.ToBase64String(NewCertificate(entry).Pfx(Password)));
                    Set("CertificatePassword", WrongPassword);
                    break;
                case "ec-pfx":
                    SetFile($"bot{entry}.pfx", (_certificates[entry] = Own(TestCertificate.CreateEcdsa())).Pfx(null));
                    break;
                case "wrong-password-pfx":
                    SetFile($"bot{entry}.pfx", NewCertificate(entry).Pfx(Password));
                    Set("CertificatePassword", WrongPassword);
                    break;
                case "no-key-pfx":
                    SetFile($"bot{entry}.cer", NewCertificate(entry).Certificate.Export(X509ContentType.Cert));
                    break;
                case "missing-pfx":
                    Set("SourceType", "Path");
                    Set("CertificateDiskPath", _paths[entry] = _folder.PathFor($"bot{entry}.pfx"));
                    break;
                case "bad-base64":
                    Set("SourceType", "Base64Encoded");
                    Set("Base64EncodedValue", "not base64!");
                    break;
                case "pem":
                    SetPath(NewCertificate(entry).Pem);
                    break;
                case "encrypted-pem":
                    SetPath(EncryptedPem());
                    Set("CertificatePassword", Password);
                    break;
                case "encrypted-pem-without-password":
                    SetPath(EncryptedPem());
                    break;
                case "wrong-password-pem":
                    SetPath(EncryptedPem());
                    Set("CertificatePassword", WrongPassword);
                    break;
                case "chain-pem":
                    {
                        TestCertificate authority = Own(TestCertificate.CreateAuthority());
                        TestCertificate leaf = Own(authority.Issue());
                        _authorities[entry] = authority;
                        _certificates[entry] = leaf;
                        SetPath(leaf.CertificatePem + leaf.KeyPem + authority.CertificatePem);
                        break;
                    }

                case "missing-pem":
                    _missing[entry] = NewCertificate(entry).Pem;
                    Set("SourceType", "Path");
                    Set("CertificateDiskPath", _paths[entry] = _folder.PathFor($"bot{entry}.pem"));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }

            void Set(string key, string value) => Config[$"{prefix}:{key}"] = value;

            void SetPath(string pem)
            {
                Set("SourceType", "Path");
                Set("CertificateDiskPath", _paths[entry] = _folder.Write($"bot{entry}.pem", pem));
            }

            void SetFile(string name, byte[] content)
            {
                Set("SourceType", "Path");
                Set("CertificateDiskPath", _paths[entry] = _folder.Write(name, content));
            }

            string EncryptedPem()
            {
                TestCertificate certificate = NewCertificate(entry);
                return certificate.CertificatePem + certificate.EncryptedKeyPem(Password);
            }
        }

        private TestCertificate NewCertificate(int entry) => _certificates[entry] = Own(TestCertificate.CreateRsa());

        private TestCertificate Own(TestCertificate certificate)
        {
            _owned.Add(certificate);
            return certificate;
        }
    }

    /// <summary>
    /// A bot registered as an app registers it, with MSAL sending its requests to <see cref="FakeEntra"/>.
    /// <see cref="Provider"/> acquires through the real authorization header provider, and records whether each request skipped the cache.
    /// </summary>
    private sealed class WireBot : IAsyncDisposable
    {
        private readonly List<bool> _forceRefresh = [];

        public WireBot(BotSettings settings, bool allCategories = false)
        {
            Container = Services(
                settings.Config,
                s =>
                {
                    s.AddConversationClient(settings.Section);
                    s.AddSingleton<IMsalHttpClientFactory>(Entra);
                },
                Logger,
                allCategories: allCategories);

            IAuthorizationHeaderProvider header = Container.GetRequiredService<IAuthorizationHeaderProvider>();

            Header
                .Setup(h => h.CreateAuthorizationHeaderForAppAsync(It.IsAny<string>(), It.IsAny<AuthorizationHeaderProviderOptions>(), It.IsAny<CancellationToken>()))
                .Returns((string scope, AuthorizationHeaderProviderOptions options, CancellationToken cancellationToken) =>
                {
                    lock (_forceRefresh)
                    {
                        _forceRefresh.Add(options.AcquireTokenOptions.ForceRefresh);
                    }

                    return header.CreateAuthorizationHeaderForAppAsync(scope, options, cancellationToken);
                });

            Provider = new BotTokenProvider(Header.Object, settings.Section, Container.GetService<IOptionsMonitor<ManagedIdentityOptions>>())
            {
                ApplicationOptions = Container.GetRequiredService<IOptionsMonitor<MicrosoftIdentityApplicationOptions>>(),
                Logger = Container.GetRequiredService<ILoggerFactory>().CreateLogger<BotTokenProvider>(),
                CredentialCheck = Container.GetKeyedService<CredentialCheck>(settings.Section),
            };
        }

        public FakeEntra Entra { get; } = new();

        public RecordingLogger Logger { get; } = new();

        public Mock<IAuthorizationHeaderProvider> Header { get; } = new(MockBehavior.Strict);

        public ServiceProvider Container { get; }

        public BotTokenProvider Provider { get; }

        public IReadOnlyList<bool> ForceRefresh
        {
            get
            {
                lock (_forceRefresh)
                {
                    return [.. _forceRefresh];
                }
            }
        }

        public Task StartAsync() => BotTokenProviderSharePointTests.StartAsync(Container);

        public async ValueTask DisposeAsync()
        {
            await Container.DisposeAsync();
            Entra.Dispose();
        }
    }

    /// <summary>
    /// Checks that the client assertion MSAL sent is signed with the certificate's private key and names the certificate, and returns its header.
    /// </summary>
    private static JsonElement VerifiedAssertion(TokenRequest request, X509Certificate2 certificate)
    {
        Assert.False(request.UsedSecret);
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", request.Form["client_assertion_type"]);

        string[] parts = request.Form["client_assertion"].Split('.');
        Assert.Equal(3, parts.Length);

        using JsonDocument headerDocument = JsonDocument.Parse(Base64UrlDecode(parts[0]));
        using JsonDocument claims = JsonDocument.Parse(Base64UrlDecode(parts[1]));
        JsonElement header = headerDocument.RootElement.Clone();
        byte[] signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        byte[] signature = Base64UrlDecode(parts[2]);
        using RSA key = certificate.GetRSAPublicKey()!;

        switch (header.GetProperty("alg").GetString())
        {
            case "PS256":
                Assert.True(key.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                Assert.Equal(Base64Url(certificate.GetCertHash(HashAlgorithmName.SHA256)), header.GetProperty("x5t#S256").GetString());
                break;
            case "RS256":
                Assert.True(key.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                Assert.Equal(Base64Url(Convert.FromHexString(certificate.GetCertHashString())), header.GetProperty("x5t").GetString());
                break;
            default:
                Assert.Fail($"The client assertion is signed with {header.GetProperty("alg")}.");
                break;
        }

        Assert.Equal(ClientId, claims.RootElement.GetProperty("iss").GetString());
        Assert.Equal(ClientId, claims.RootElement.GetProperty("sub").GetString());
        Assert.Contains(request.Tenant, claims.RootElement.GetProperty("aud").GetString(), StringComparison.Ordinal);

        return header;
    }

    /// <summary>The certificates in a client assertion's <c>x5c</c> header, which may be one string or an array.</summary>
    private static string[] X5c(JsonElement header)
    {
        if (!header.TryGetProperty("x5c", out JsonElement x5c))
        {
            return [];
        }

        return x5c.ValueKind == JsonValueKind.Array ? [.. x5c.EnumerateArray().Select(c => c.GetString()!)] : [x5c.GetString()!];
    }

    /// <summary>Checks a token request was made with the given entry of the settings.</summary>
    private static void AssertSentWith(BotSettings settings, TokenRequest request, int entry)
    {
        switch (settings.KindOf(entry))
        {
            case "secret":
                Assert.True(request.UsedSecret);
                break;
            case "assertion-file":
                Assert.False(request.UsedSecret);
                Assert.Equal(settings.Assertion, request.Form["client_assertion"]);
                break;
            default:
                VerifiedAssertion(request, settings.Certificate(entry));
                break;
        }
    }

    /// <summary>Checks a token request was made with the credential a log line names: the secret, or the entry at the end of the setting.</summary>
    private static void AssertSentWith(BotSettings settings, TokenRequest request, string credential)
    {
        if (credential == "a client secret")
        {
            Assert.True(request.UsedSecret);
            return;
        }

        AssertSentWith(settings, request, int.Parse(credential[(credential.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Each credential the bot can have, through Microsoft.Identity.Web and MSAL. SharePoint tokens come from the certificate or signed assertion, signed with
    /// the key the credential loader read, PEM files included. The bot's other tokens use the first credential, as they did before.
    /// </summary>
    [Theory]
    [InlineData("secret,certificate", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("certificate,secret", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("certificate", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("secret,pem", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("secret,encrypted-pem", "a client secret", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("pem", "the certificate from AzureAd:ClientCredentials:0", "the certificate from AzureAd:ClientCredentials:0")]
    [InlineData("secret,assertion-file", "a client secret", "a signed assertion from the file in AzureAd:ClientCredentials:1")]
    [InlineData("assertion-file", "a signed assertion from the file in AzureAd:ClientCredentials:0", "a signed assertion from the file in AzureAd:ClientCredentials:0")]
    public async Task OnTheWire_GetsSharePointTokensWithTheCertificateOrAssertion_AndTheBotsTokensWithItsFirstCredential(
        string configured, string botCredential, string sharePointCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        string? botToken = await bot.Provider.GetAppTokenAsync(BotScope);
        string? sharePointToken = await bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant);

        // The second one comes from the cache.
        Assert.Equal(sharePointToken, await bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant));

        Assert.Equal(2, bot.Entra.TokenRequests.Count);
        Assert.Equal(HomeTenant, bot.Entra.TokenRequests[0].Tenant);
        AssertSentWith(settings, bot.Entra.TokenRequests[0], botCredential);
        Assert.Equal(FileTenant, bot.Entra.TokenRequests[1].Tenant);
        AssertSentWith(settings, bot.Entra.TokenRequests[1], sharePointCredential);
        Assert.Equal(botCredential == "a client secret", BotTokenProvider.IsIssuedForClientSecret(botToken!));
        Assert.False(BotTokenProvider.IsIssuedForClientSecret(sharePointToken!));

        Assert.Equal([L1(settings.Fill(botCredential)), L2(settings.Fill(sharePointCredential))], Logged(bot.Logger));
    }

    /// <summary>
    /// The SharePoint options share the app token cache with the bot's own options. A token the bot got with its secret for the same scope and tenant
    /// comes back from the cache, so it's skipped and the certificate is used.
    /// </summary>
    [Fact]
    public async Task OnTheWire_SkipsASecretIssuedTokenTheBotAlreadyHasInTheCache()
    {
        using BotSettings settings = BotSettings.With("secret,certificate");
        await using WireBot bot = new(settings);

        AuthorizationHeaderProviderOptions options = BotTokenProvider.CreateOptions("AzureAd", null, out _);
        options.AcquireTokenOptions.Tenant = FileTenant;
        await bot.Header.Object.CreateAuthorizationHeaderForAppAsync(SharePointScope, options);

        string? token = await bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant);

        Assert.False(BotTokenProvider.IsIssuedForClientSecret(token!));
        Assert.Equal(new[] { true, false }, bot.Entra.TokenRequests.Select(r => r.UsedSecret));
        VerifiedAssertion(bot.Entra.TokenRequests[1], settings.Certificate(1));
        Assert.Equal(new[] { false, false, true }, bot.ForceRefresh);
        Assert.DoesNotContain(bot.Logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// A certificate that doesn't load is logged at startup. SharePoint tokens fail with Microsoft.Identity.Web's error, without a request,
    /// and the bot's own tokens skip the certificate and use the secret after it.
    /// </summary>
    [Fact]
    public async Task OnTheWire_ThrowsTheLoadError_WhenTheSharePointCertificateDoesNotLoad_WhileTheBotUsesItsSecret()
    {
        using BotSettings settings = BotSettings.With("missing-pem,secret");
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant));
        Assert.Empty(bot.Entra.TokenRequests);

        string? botToken = await bot.Provider.GetAppTokenAsync(BotScope);

        Assert.True(Assert.Single(bot.Entra.TokenRequests).UsedSecret);
        Assert.True(BotTokenProvider.IsIssuedForClientSecret(botToken!));

        // Only a download warns that it went without a token.
        Assert.Equal([L4("AzureAd:ClientCredentials:0", settings.Fill("the file {p0} doesn't exist")), L1("a client secret")], Logged(bot.Logger));
    }

    /// <summary>
    /// <see cref="BotTokenProvider.GetAppTokenAsync"/> gets every token with the bot's first credential, as the release does, even for a SharePoint scope
    /// when the bot also has a certificate or signed assertion. It warns once that SharePoint doesn't support the token for file downloads.
    /// </summary>
    [Theory]
    [InlineData("secret,pem", "the certificate from AzureAd:ClientCredentials:1")]
    [InlineData("secret,assertion-file", "a signed assertion from the file in AzureAd:ClientCredentials:1")]
    public async Task OnTheWire_GetAppTokenAsync_UsesTheBotsFirstCredential_ForEveryScope(string configured, string sharePointCredential)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        string? sharePointToken = await bot.Provider.GetAppTokenAsync(SharePointScope, FileTenant);
        string? graphToken = await bot.Provider.GetAppTokenAsync(GraphScope, FileTenant);
        string? botToken = await bot.Provider.GetAppTokenAsync(BotScope);

        Assert.Equal(new[] { FileTenant, FileTenant, HomeTenant }, bot.Entra.TokenRequests.Select(r => r.Tenant));
        Assert.All(bot.Entra.TokenRequests, r => Assert.True(r.UsedSecret));
        Assert.All(new[] { sharePointToken, graphToken, botToken }, token => Assert.True(BotTokenProvider.IsIssuedForClientSecret(token!)));
        Assert.Equal([L1("a client secret"), L2(settings.Fill(sharePointCredential)), L5()], Logged(bot.Logger));
    }

    [Fact]
    public async Task OnTheWire_GetAppTokenAsync_ReturnsTheSecretsToken_AndWarnsOnce_WhenThereIsNoSharePointCredential()
    {
        using BotSettings settings = BotSettings.With("secret");
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        string? token = await bot.Provider.GetAppTokenAsync(SharePointScope, FileTenant);

        Assert.Equal(token, await bot.Provider.GetAppTokenAsync(SharePointScope, FileTenant));
        Assert.True(BotTokenProvider.IsIssuedForClientSecret(token!));
        Assert.True(Assert.Single(bot.Entra.TokenRequests).UsedSecret);
        Assert.Equal([L1("a client secret"), L3(Fix), L5()], Logged(bot.Logger));
    }

    /// <summary>
    /// The reverse of <see cref="OnTheWire_SkipsASecretIssuedTokenTheBotAlreadyHasInTheCache"/>. After a download, <see cref="BotTokenProvider.GetAppTokenAsync"/>
    /// for the same SharePoint scope and tenant gets the download's token from the cache the two options share, without asking Entra. The release has no
    /// SharePoint options, so there it would have got a token with the secret. Another tenant isn't in the cache, so it still gets one with the secret.
    /// </summary>
    [Fact]
    public async Task OnTheWire_GetAppTokenAsync_GetsTheDownloadsTokenFromTheSharedCache_ForTheSameScopeAndTenant()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        await using WireBot bot = new(settings);
        await bot.StartAsync();

        string? downloadToken = await bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant);
        string? sameTenant = await bot.Provider.GetAppTokenAsync(SharePointScope, FileTenant);
        string? otherTenant = await bot.Provider.GetAppTokenAsync(SharePointScope, HomeTenant);

        Assert.False(BotTokenProvider.IsIssuedForClientSecret(downloadToken!));
        Assert.Equal(downloadToken, sameTenant);
        Assert.True(BotTokenProvider.IsIssuedForClientSecret(otherTenant!));
        Assert.Equal(new[] { (FileTenant, false), (HomeTenant, true) }, bot.Entra.TokenRequests.Select(r => (r.Tenant, r.UsedSecret)));
        Assert.Equal([L1("a client secret"), L2(settings.Fill("the certificate from AzureAd:ClientCredentials:1")), L5()], Logged(bot.Logger));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnTheWire_SendsTheCertificateInX5c_OnlyWhenAsked(bool sendX5C)
    {
        using BotSettings settings = BotSettings.With("secret,chain-pem", sendX5C: sendX5C);
        await using WireBot bot = new(settings);

        await bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant);

        string[] x5c = X5c(VerifiedAssertion(Assert.Single(bot.Entra.TokenRequests), settings.Certificate(1)));

        if (sendX5C)
        {
            Assert.Equal(Convert.ToBase64String(settings.Certificate(1).RawData), Assert.Single(x5c));
        }
        else
        {
            Assert.Empty(x5c);
        }
    }

    /// <summary>The certificate is loaded once, when the host starts, and kept for the life of the app.</summary>
    [Fact]
    public async Task OnTheWire_KeepsTheCertificateItLoadedAtStartup_WhenTheFileGoesAway()
    {
        using BotSettings settings = BotSettings.With("secret,pem");
        await using WireBot bot = new(settings);
        await bot.StartAsync();
        File.Delete(settings.PathOf(1));

        string? token = await bot.Provider.GetSharePointTokenAsync(SharePointScope, FileTenant);

        Assert.False(BotTokenProvider.IsIssuedForClientSecret(token!));
        VerifiedAssertion(Assert.Single(bot.Entra.TokenRequests), settings.Certificate(1));
        Assert.DoesNotContain(bot.Logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>Every log line, from this SDK, Microsoft.Identity.Web and MSAL, as the bot starts and gets tokens with a credential that works or one that doesn't.</summary>
    [Theory]
    [InlineData("secret,encrypted-pem")]
    [InlineData("secret,missing-pem")]
    [InlineData("secret,wrong-password-pem")]
    [InlineData("secret,wrong-password-certificate")]
    public async Task OnTheWire_NeverLogsTheSecretThePasswordOrAToken(string configured)
    {
        using BotSettings settings = BotSettings.With(configured);
        await using WireBot bot = new(settings, allCategories: true);
        List<string> tokens = [];

        await bot.StartAsync();
        tokens.Add((await bot.Provider.GetAppTokenAsync(BotScope))!);
        tokens.Add((await bot.Provider.GetAppTokenAsync(SharePointScope, FileTenant))!);

        try
        {
            tokens.Add((await bot.Provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant))!);
        }
        catch (ArgumentException)
        {
            // The certificate didn't load.
        }

        Assert.NotEmpty(bot.Logger.Entries);
        Assert.All(bot.Logger.Entries, entry =>
        {
            string logged = entry.Message + entry.Exception;

            Assert.DoesNotContain(BotSettings.Secret, logged, StringComparison.Ordinal);
            Assert.DoesNotContain(BotSettings.Password, logged, StringComparison.Ordinal);
            Assert.DoesNotContain(BotSettings.WrongPassword, logged, StringComparison.Ordinal);
            Assert.All(tokens, token => Assert.DoesNotContain(token, logged, StringComparison.Ordinal));
        });
    }
}
