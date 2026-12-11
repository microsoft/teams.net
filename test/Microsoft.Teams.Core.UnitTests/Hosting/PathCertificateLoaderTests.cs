// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Core.Hosting;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

/// <summary>
/// <see cref="PathCertificateLoader"/>: a <c>Path</c> credential can point at a PEM file as well as a PFX file.
/// <para>PEM files are read here. PFX files go to Microsoft.Identity.Web's own loader, and these tests check they still load as before.</para>
/// </summary>
public class PathCertificateLoaderTests
{
    private const string Password = "not-a-real-password";
    private const string Setting = "AzureAd:ClientCredentials:0";

    private static ServiceProvider Services(Action<IServiceCollection>? register = null)
    {
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:ClientId"] = "6c2b8a1e-3f4d-4b7a-9e1c-2d5f8a7b6c01",
            ["AzureAd:TenantId"] = "0d9f3a2b-1c4e-4f6a-8b7d-5e2c1a9f3b02",
            ["AzureAd:ClientCredentials:0:SourceType"] = "ClientSecret",
            ["AzureAd:ClientCredentials:0:ClientSecret"] = "not-a-real-secret",
        }).Build());
        services.AddLogging();
        (register ?? (s => s.AddBotApplication()))(services);
        return services.BuildServiceProvider();
    }

    private static CredentialDescription PathCredential(string file, string? password = null)
        => new() { SourceType = CredentialSource.Path, CertificateDiskPath = file, CertificatePassword = password };

    private static async Task<CredentialDescription> LoadAsync(string file, string? password = null)
    {
        CredentialDescription credential = PathCredential(file, password);
        await new PathCertificateLoader().LoadIfNeededAsync(credential);
        return credential;
    }

    private static async Task<Exception> FailToLoadAsync(string file, string? password = null)
    {
        CredentialDescription credential = PathCredential(file, password);
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => new PathCertificateLoader().LoadIfNeededAsync(credential));

        // Nothing is kept, so the next request tries again.
        Assert.Null(credential.Certificate);
        Assert.Null(credential.CachedValue);
        return error;
    }

    /// <summary>The certificate loaded, with a private key that signs what the certificate's public key verifies.</summary>
    private static void AssertLoaded(X509Certificate2 expected, CredentialDescription credential)
    {
        X509Certificate2 loaded = Assert.IsType<X509Certificate2>(credential.Certificate);
        Assert.Same(loaded, credential.CachedValue);
        Assert.Equal(expected.RawData, loaded.RawData);
        Assert.True(loaded.HasPrivateKey);

        byte[] data = "signed by the loaded key"u8.ToArray();

        using RSA rsa = expected.GetRSAPublicKey()!;
        using RSA key = loaded.GetRSAPrivateKey()!;
        Assert.True(rsa.VerifyData(data, key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    // ── The loader token acquisition uses ──

    [Fact]
    public void TheCredentialsLoaderTokenAcquisitionUses_ReadsPathCredentialsWithThisLoader()
    {
        using ServiceProvider services = Services();

        DefaultCredentialsLoader loader = Assert.IsAssignableFrom<DefaultCredentialsLoader>(services.GetRequiredService<ICredentialsLoader>());

        Assert.IsType<PathCertificateLoader>(loader.CredentialSourceLoaders[CredentialSource.Path]);
    }

    [Fact]
    public void IsRegisteredOnce_WhenSeveralRegistrationsRun()
    {
        using ServiceProvider services = Services(s => s.AddConversationClient().AddUserTokenClient().AddBotApplication());

        Assert.Single(services.GetServices<ICredentialSourceLoader>().OfType<PathCertificateLoader>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCredentialsLoaderTokenAcquisitionUses_LoadsAPemFile(bool encrypted)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = folder.Write("bot.pem", certificate.CertificatePem + (encrypted ? certificate.EncryptedKeyPem(Password) : certificate.KeyPem));
        CredentialDescription credential = PathCredential(file, encrypted ? Password : null);
        using ServiceProvider services = Services();

        await services.GetRequiredService<ICredentialsLoader>().LoadCredentialsIfNeededAsync(credential);

        AssertLoaded(certificate.Certificate, credential);
    }

    [Fact]
    public async Task TheCredentialsLoaderTokenAcquisitionUses_TriesAgain_WhenTheFileShowsUpLater()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        CredentialDescription credential = PathCredential(folder.PathFor("bot.pem"));
        using ServiceProvider services = Services();
        ICredentialsLoader loader = services.GetRequiredService<ICredentialsLoader>();

        await Assert.ThrowsAnyAsync<Exception>(() => loader.LoadCredentialsIfNeededAsync(credential));

        folder.Write("bot.pem", certificate.Pem);
        await loader.LoadCredentialsIfNeededAsync(credential);

        AssertLoaded(certificate.Certificate, credential);
    }

    // ── PEM ──

    [Theory]
    [InlineData("certificate,key")]
    [InlineData("key,certificate")]
    public async Task LoadsTheCertificateAndKey_InEitherOrder(string order)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string pem = order == "certificate,key" ? certificate.CertificatePem + "\n" + certificate.KeyPem : certificate.KeyPem + "\n" + certificate.CertificatePem;

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", pem)));
    }

    /// <summary>A PEM file can carry the certificate's chain. The certificate is the one that matches the key, wherever it is.</summary>
    [Theory]
    [InlineData("leaf,ca,key")]
    [InlineData("ca,leaf,key")]
    [InlineData("key,ca,leaf")]
    public async Task LoadsTheCertificateThatMatchesTheKey_WhereverItIsInTheChain(string order)
    {
        using TestCertificate authority = TestCertificate.CreateAuthority();
        using TestCertificate leaf = authority.Issue();
        using TestFolder folder = new();
        string pem = string.Join("\n", order.Split(',').Select(part => part switch
        {
            "leaf" => leaf.CertificatePem,
            "ca" => authority.CertificatePem,
            _ => leaf.KeyPem,
        }));

        AssertLoaded(leaf.Certificate, await LoadAsync(folder.Write("bot.pem", pem)));
    }

    [Fact]
    public async Task LoadsAKeyInTheTraditionalFormat()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", certificate.CertificatePem + certificate.TraditionalKeyPem)));
    }

    /// <summary>Microsoft Entra ID accepts only RSA, so an EC key is refused when it loads rather than when it's first used.</summary>
    [Theory]
    [InlineData("EC PRIVATE KEY")]
    [InlineData("PRIVATE KEY")]
    public async Task RefusesAnEcKey(string label)
    {
        using TestCertificate certificate = TestCertificate.CreateEcdsa();
        using TestFolder folder = new();
        string key = label == "EC PRIVATE KEY" ? certificate.TraditionalKeyPem : certificate.KeyPem;
        Assert.Contains($"-----BEGIN {label}-----", key, StringComparison.Ordinal);

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + key));

        Assert.IsAssignableFrom<CryptographicException>(error);
        Assert.Equal(PathCertificateLoader.NotRsaMessage, error.Message);
    }

    /// <summary>An RSA certificate with an EC key is refused as not RSA, rather than with .NET's reason, whether or not the key is encrypted.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusesAnEcKey_WithAnRsaCertificate(bool encrypted)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestCertificate ec = TestCertificate.CreateEcdsa();
        using TestFolder folder = new();
        string key = encrypted ? ec.EncryptedKeyPem(Password) : ec.KeyPem;

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + key), encrypted ? Password : null);

        Assert.IsAssignableFrom<CryptographicException>(error);
        Assert.Equal(PathCertificateLoader.NotRsaMessage, error.Message);
    }

    /// <summary>OpenSSL writes "Bag Attributes" lines above each block when it converts a PFX file to PEM.</summary>
    [Theory]
    [InlineData("byte order mark")]
    [InlineData("bag attributes")]
    public async Task LoadsAPemFile_WithSomethingBeforeTheFirstBlock(string prefix)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = prefix == "byte order mark"
            ? folder.Write("bot.pem", "\r\n" + certificate.Pem, byteOrderMark: true)
            : folder.Write("bot.pem", "Bag Attributes\n    localKeyID: 01 00 00 00\nsubject=CN = zz-teams-sdk-test\n" + certificate.CertificatePem
                + "Bag Attributes\n    localKeyID: 01 00 00 00\nKey Attributes: <No Attributes>\n" + certificate.KeyPem);

        AssertLoaded(certificate.Certificate, await LoadAsync(file));
    }

    [Fact]
    public async Task LoadsAnEncryptedKey_WithThePassword()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", certificate.CertificatePem + certificate.EncryptedKeyPem(Password)), Password));
    }

    [Fact]
    public async Task IgnoresThePassword_WhenTheKeyIsNotEncrypted()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", certificate.Pem), Password));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AsksForThePassword_WhenTheKeyIsEncrypted(string? password)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = folder.Write("bot.pem", certificate.CertificatePem + certificate.EncryptedKeyPem(Password));

        Exception error = await FailToLoadAsync(file, password);

        Assert.Equal(PathCertificateLoader.MissingPasswordMessage, error.Message);
        Assert.Equal($"the private key is encrypted. Set {Setting}:CertificatePassword", CredentialCheck.ReasonFor(PathCredential(file, password), Setting, error));
    }

    /// <summary>Also when the file's chain has an EC certificate, since the key itself is RSA.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaysThePasswordIsWrong_WhenItDoesNotDecryptTheKey(bool ecIssuer)
    {
        using TestCertificate? authority = ecIssuer ? TestCertificate.CreateAuthority(ecdsa: true) : null;
        using TestCertificate certificate = authority?.Issue() ?? TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = folder.Write("bot.pem", certificate.CertificatePem + authority?.CertificatePem + certificate.EncryptedKeyPem(Password));

        Exception error = await FailToLoadAsync(file, "not-the-password");

        Assert.Equal(PathCertificateLoader.UnreadablePfxMessage, error.Message);
        Assert.Equal(PathCertificateLoader.UnreadablePfxMessage, CredentialCheck.ReasonFor(PathCredential(file), Setting, error));
    }

    /// <summary>.NET can't read OpenSSL's legacy encrypted key format, which has <c>Proc-Type</c> and <c>DEK-Info</c> headers.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(Password)]
    public async Task ExplainsALegacyEncryptedKey(string? password)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string legacyKey = "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-256-CBC,"
            + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "\n\n"
            + Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)) + "\n-----END RSA PRIVATE KEY-----\n";

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + legacyKey), password);

        Assert.Equal(password is null ? PathCertificateLoader.MissingPasswordMessage : PathCertificateLoader.LegacyEncryptionMessage, error.Message);
    }

    [Fact]
    public async Task SaysTheFileHasNoPrivateKey()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem));

        Assert.Equal(PathCertificateLoader.NoPrivateKeyMessage, error.Message);
    }

    /// <summary>A private key block that isn't valid base64 is reported as damaged, not missing.</summary>
    [Theory]
    [InlineData("PRIVATE KEY")]
    [InlineData("RSA PRIVATE KEY")]
    public async Task SaysThePrivateKeyIsDamaged_WhenItsBlockCannotBeDecoded(string label)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + $"-----BEGIN {label}-----\nnot*base64!\n-----END {label}-----\n"));

        Assert.Equal(PathCertificateLoader.DamagedKeyMessage, error.Message);
    }

    [Fact]
    public async Task SaysTheFileHasNoCertificate()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.KeyPem));

        Assert.Equal(PathCertificateLoader.NoCertificateMessage, error.Message);
    }

    [Fact]
    public async Task SaysNoCertificateMatchesTheKey()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestCertificate other = TestCertificate.CreateRsa("CN=zz-teams-sdk-test-other");
        using TestFolder folder = new();

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + other.KeyPem));

        Assert.Equal(PathCertificateLoader.MismatchMessage, error.Message);
    }

    /// <summary>A missing file goes to Microsoft.Identity.Web's loader, which fails as it does without this loader. The startup check says why.</summary>
    [Theory]
    [InlineData("missing.pem")]
    [InlineData("missing.pfx")]
    public async Task FailsAsTheBuiltInLoaderDoes_WhenTheFileDoesNotExist(string name)
    {
        using TestFolder folder = new();
        string file = folder.PathFor(name);

        Exception error = await FailToLoadAsync(file);
        Exception builtIn = await Assert.ThrowsAnyAsync<Exception>(() => new DefaultCredentialsLoader().LoadCredentialsIfNeededAsync(PathCredential(file)));

        Assert.Equal(builtIn.GetType(), error.GetType());
        Assert.Equal($"the file {file} doesn't exist", CredentialCheck.ReasonFor(PathCredential(file), Setting, error));
    }

    // ── PFX, read by Microsoft.Identity.Web's own loader ──

    /// <summary>A PFX file with no password can have it encoded as an empty string or as nothing at all. Both load without a password set.</summary>
    [Theory]
    [InlineData(Password, false, Password)]
    [InlineData(Password, true, Password)]
    [InlineData("", false, null)]
    [InlineData("", true, null)]
    [InlineData(null, false, null)]
    [InlineData(null, true, null)]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    public async Task LoadsAPfxFile(string? password, bool legacy, string? configuredPassword)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        byte[] pfx = certificate.Pfx(password, legacy);

        if (string.IsNullOrEmpty(password))
        {
            // The two encodings really are different.
            Pkcs12Info info = Pkcs12Info.Decode(pfx, out _);
            Assert.True(info.VerifyMac(password));
            Assert.False(info.VerifyMac(password is null ? string.Empty : null));
        }

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pfx", pfx), configuredPassword));
    }

    /// <summary>The built-in loader's error is passed on unchanged. The startup check says why.</summary>
    [Theory]
    [InlineData("not-the-password")]
    [InlineData(null)]
    public async Task PassesOnTheBuiltInError_WhenThePfxPasswordIsWrong(string? configuredPassword)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = folder.Write("bot.pfx", certificate.Pfx(Password));

        Exception error = await FailToLoadAsync(file, configuredPassword);
        Exception builtIn = await Assert.ThrowsAnyAsync<Exception>(() => new DefaultCredentialsLoader().LoadCredentialsIfNeededAsync(PathCredential(file, configuredPassword)));

        Assert.IsAssignableFrom<CryptographicException>(error);
        Assert.Equal(builtIn.Message, error.Message);
        Assert.Equal(PathCertificateLoader.UnreadablePfxMessage, CredentialCheck.ReasonFor(PathCredential(file, configuredPassword), Setting, error));
    }

    /// <summary>
    /// Microsoft.Identity.Web loads a certificate with no private key, or with an EC key, and MSAL fails when it signs.
    /// The startup check reports either.
    /// </summary>
    [Theory]
    [InlineData("no private key")]
    [InlineData("ec")]
    public async Task LoadsAsTheBuiltInLoaderDoes_AndTheStartupCheckSaysWhyItCannotBeUsed(string kind)
    {
        using TestCertificate certificate = kind == "ec" ? TestCertificate.CreateEcdsa() : TestCertificate.CreateRsa();
        using TestFolder folder = new();
        string file = kind == "ec"
            ? folder.Write("bot.pfx", certificate.Pfx(null))
            : folder.Write("bot.cer", certificate.Certificate.Export(X509ContentType.Cert));

        CredentialDescription credential = await LoadAsync(file);

        Assert.Equal(certificate.Certificate.RawData, Assert.IsType<X509Certificate2>(credential.Certificate).RawData);
        Assert.Equal(kind == "ec" ? PathCertificateLoader.NotRsaMessage : PathCertificateLoader.NoPrivateKeyMessage, CredentialCheck.ReasonFor(credential));
    }

    // ── Base64, read by Microsoft.Identity.Web's own loader ──

    [Theory]
    [InlineData(Password)]
    [InlineData(null)]
    public async Task TheCredentialsLoaderTokenAcquisitionUses_LoadsABase64Pfx(string? password)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        CredentialDescription credential = new()
        {
            SourceType = CredentialSource.Base64Encoded,
            Base64EncodedValue = Convert.ToBase64String(certificate.Pfx(password)),
            CertificatePassword = password,
        };

        await Services().GetRequiredService<ICredentialsLoader>().LoadCredentialsIfNeededAsync(credential);

        AssertLoaded(certificate.Certificate, credential);
    }

    [Theory]
    [InlineData("not base64!", null, $"{Setting}:Base64EncodedValue isn't valid base64")]
    [InlineData("pfx", "not-the-password", PathCertificateLoader.UnreadablePfxMessage)]
    public async Task ExplainsWhyABase64CertificateDidNotLoad(string value, string? password, string reason)
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        CredentialDescription credential = new()
        {
            SourceType = CredentialSource.Base64Encoded,
            Base64EncodedValue = value == "pfx" ? Convert.ToBase64String(certificate.Pfx(Password)) : value,
            CertificatePassword = password,
        };

        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => Services().GetRequiredService<ICredentialsLoader>().LoadCredentialsIfNeededAsync(credential));

        Assert.Equal(reason, CredentialCheck.ReasonFor(credential, Setting, error));
    }

    // ── Other PEM contents ──

    [Fact]
    public async Task UsesTheFirstPrivateKey_WhenTheFileHasTwo()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestCertificate other = TestCertificate.CreateRsa("CN=zz-teams-sdk-test-other");
        using TestFolder folder = new();

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", certificate.CertificatePem + certificate.KeyPem + other.KeyPem)));
    }

    [Fact]
    public async Task PassesOverABlockThatIsNeitherACertificateNorAPrivateKey()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using RSA publicKey = certificate.Certificate.GetRSAPublicKey()!;
        using TestFolder folder = new();

        string pem = certificate.CertificatePem + publicKey.ExportSubjectPublicKeyInfoPem() + "\n" + certificate.KeyPem;

        AssertLoaded(certificate.Certificate, await LoadAsync(folder.Write("bot.pem", pem)));
    }

    /// <summary>A private key that isn't encrypted but can't be read fails with .NET's reason.</summary>
    [Fact]
    public async Task SaysWhyAnUnencryptedPrivateKeyCannotBeRead()
    {
        using TestCertificate certificate = TestCertificate.CreateRsa();
        using TestFolder folder = new();

        Exception error = await FailToLoadAsync(folder.Write("bot.pem", certificate.CertificatePem + "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n"));

        CryptographicException unreadable = Assert.IsType<CryptographicException>(error);
        Assert.NotNull(unreadable.InnerException);
        Assert.Equal(unreadable.InnerException.Message, unreadable.Message);
    }

    /// <summary>A <c>Path</c> credential with no file set goes to Microsoft.Identity.Web's own loader, so it does what it did on the release.</summary>
    [Fact]
    public async Task HandsACredentialWithNoFileToTheBuiltInLoader()
    {
        CredentialDescription credential = new() { SourceType = CredentialSource.Path };
        CredentialDescription builtIns = new() { SourceType = CredentialSource.Path };

        Exception? error = await Record.ExceptionAsync(() => new PathCertificateLoader().LoadIfNeededAsync(credential));
        Exception? expected = await Record.ExceptionAsync(() => new DefaultCredentialsLoader().CredentialSourceLoaders[CredentialSource.Path].LoadIfNeededAsync(builtIns));

        Assert.Equal((expected?.GetType(), expected?.Message), (error?.GetType(), error?.Message));
        Assert.Equal(builtIns.Certificate is null, credential.Certificate is null);
    }
}
