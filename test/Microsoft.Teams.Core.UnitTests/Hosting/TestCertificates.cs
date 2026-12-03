// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

/// <summary>
/// A certificate and its private key, made when a test runs so no key is checked in. Nothing is added to a certificate store.
/// </summary>
internal sealed class TestCertificate : IDisposable
{
    private static readonly DateTimeOffset s_notBefore = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset s_notAfter = DateTimeOffset.UtcNow.AddDays(30);

    private readonly AsymmetricAlgorithm _key;

    private TestCertificate(X509Certificate2 certificate, AsymmetricAlgorithm key)
    {
        Certificate = certificate;
        _key = key;
    }

    /// <summary>The certificate, with its private key.</summary>
    public X509Certificate2 Certificate { get; }

    // Each block ends with a line break, as in a file, so blocks can be put together.
    public string CertificatePem => Certificate.ExportCertificatePem() + "\n";

    /// <summary>The private key as unencrypted PKCS#8, as <c>openssl pkcs12 -nodes</c> and OpenSSL 3 write it.</summary>
    public string KeyPem => _key.ExportPkcs8PrivateKeyPem() + "\n";

    /// <summary>The private key as <c>RSA PRIVATE KEY</c> or <c>EC PRIVATE KEY</c>, as older OpenSSL writes it.</summary>
    public string TraditionalKeyPem => _key switch
    {
        RSA rsa => rsa.ExportRSAPrivateKeyPem() + "\n",
        ECDsa ecdsa => ecdsa.ExportECPrivateKeyPem() + "\n",
        _ => throw new InvalidOperationException(),
    };

    /// <summary>The certificate followed by its private key, the usual shape of a PEM file.</summary>
    public string Pem => CertificatePem + KeyPem;

    public static TestCertificate CreateRsa(string subject = "CN=zz-teams-sdk-test")
    {
        RSA key = RSA.Create(2048);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return new(request.CreateSelfSigned(s_notBefore, s_notAfter), key);
    }

    public static TestCertificate CreateEcdsa(string subject = "CN=zz-teams-sdk-test-ec")
    {
        ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256);
        return new(request.CreateSelfSigned(s_notBefore, s_notAfter), key);
    }

    /// <summary>A certificate authority, to issue a certificate with a chain. Its key is RSA unless <paramref name="ecdsa"/> is set.</summary>
    public static TestCertificate CreateAuthority(string subject = "CN=zz-teams-sdk-test-ca", bool ecdsa = false)
    {
        AsymmetricAlgorithm key = ecdsa ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
        CertificateRequest request = key is ECDsa ec ? new(subject, ec, HashAlgorithmName.SHA256) : new(subject, (RSA)key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return new(request.CreateSelfSigned(s_notBefore.AddDays(-1), s_notAfter.AddDays(1)), key);
    }

    /// <summary>An RSA certificate this authority issues.</summary>
    public TestCertificate Issue(string subject = "CN=zz-teams-sdk-test-leaf")
    {
        RSA key = RSA.Create(2048);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 issued = _key is ECDsa ecdsa
            ? request.Create(Certificate.SubjectName, X509SignatureGenerator.CreateForECDsa(ecdsa), s_notBefore, s_notAfter, RandomNumberGenerator.GetBytes(8))
            : request.Create(Certificate, s_notBefore, s_notAfter, RandomNumberGenerator.GetBytes(8));
        return new(issued.CopyWithPrivateKey(key), key);
    }

    /// <summary>The private key as encrypted PKCS#8 (<c>ENCRYPTED PRIVATE KEY</c>), with AES-256.</summary>
    public string EncryptedKeyPem(string password)
        => _key.ExportEncryptedPkcs8PrivateKeyPem(password.AsSpan(), new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000)) + "\n";

    /// <summary>
    /// A PKCS#12 file. AES-256 with SHA-256 is what OpenSSL 3 writes; 3DES with SHA-1 is the older format Windows and OpenSSL 1.1 write.
    /// <para>A <c>null</c> password and an empty one are encoded differently, and files with either are around.</para>
    /// </summary>
    public byte[] Pfx(string? password, bool legacy = false)
    {
        HashAlgorithmName hash = legacy ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256;
        PbeParameters encryption = new(legacy ? PbeEncryptionAlgorithm.TripleDes3KeyPkcs12 : PbeEncryptionAlgorithm.Aes256Cbc, hash, 2048);

        Pkcs12SafeContents certificates = new();
        certificates.AddCertificate(Certificate);

        Pkcs12SafeContents keys = new();
        keys.AddShroudedKey(_key, password, encryption);

        Pkcs12Builder builder = new();
        builder.AddSafeContentsEncrypted(certificates, password, encryption);
        builder.AddSafeContentsUnencrypted(keys);
        builder.SealWithMac(password, hash, 2048);

        return builder.Encode();
    }

    public void Dispose()
    {
        Certificate.Dispose();
        _key.Dispose();
    }
}

/// <summary>
/// A folder under the temp folder for a test's files, deleted with them when the test ends.
/// </summary>
internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        Directory.CreateDirectory(Root);
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"zz-teams-sdk-{Guid.NewGuid():N}");

    public string PathFor(string name) => Path.Combine(Root, name);

    public string Write(string name, string content, bool byteOrderMark = false)
    {
        string file = PathFor(name);
        File.WriteAllText(file, content, new UTF8Encoding(byteOrderMark));
        return file;
    }

    public string Write(string name, byte[] content)
    {
        string file = PathFor(name);
        File.WriteAllBytes(file, content);
        return file;
    }

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
