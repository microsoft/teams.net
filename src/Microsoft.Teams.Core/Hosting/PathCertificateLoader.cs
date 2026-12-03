// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;

namespace Microsoft.Teams.Core.Hosting;

/// <summary>
/// Loads the certificate a <see cref="CredentialSource.Path"/> credential points at, in place of Microsoft.Identity.Web's own loader, which reads PFX files only.
/// <para>A PEM file holds the certificate and its private key, plus any chain, in one file. An encrypted key is decrypted with <c>CertificatePassword</c>.
/// The key must be RSA, because Microsoft Entra ID accepts only RSA.
/// Anything that isn't PEM goes to Microsoft.Identity.Web's loader.</para>
/// </summary>
internal sealed class PathCertificateLoader : ICredentialSourceLoader
{
    /// <summary>The reason given for an encrypted key with no password. The startup check names the setting in its place.</summary>
    internal const string MissingPasswordMessage = "the private key is encrypted. Set CertificatePassword";

    internal const string UnreadablePfxMessage = "the password is wrong or the file is damaged";

    internal const string NoPrivateKeyMessage = "the file has no private key";

    internal const string DamagedKeyMessage = "the private key in the file is damaged";

    internal const string NoCertificateMessage = "the file has no certificate";

    internal const string MismatchMessage = "none of the certificates in the file matches the private key";

    internal const string RsaOid = "1.2.840.113549.1.1.1";

    internal const string NotRsaMessage = "the certificate must use an RSA key; Microsoft Entra ID supports only RSA";

    internal const string LegacyEncryptionMessage = "the private key uses OpenSSL's legacy encryption, which .NET can't read. Convert it to PKCS#8 with openssl pkcs8 -topk8";

    private static readonly string[] s_keyLabels = ["PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "RSA PRIVATE KEY", "EC PRIVATE KEY"];

    // The built-in loader is internal to Microsoft.Identity.Web, so it's taken from a loader that has it.
    private readonly ICredentialSourceLoader _builtIn = new DefaultCredentialsLoader().CredentialSourceLoaders[CredentialSource.Path];

    public CredentialSource CredentialSource => CredentialSource.Path;

    public async Task LoadIfNeededAsync(CredentialDescription credentialDescription, CredentialSourceLoaderParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(credentialDescription);

        string? path = credentialDescription.CertificateDiskPath;

        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            byte[] content = await File.ReadAllBytesAsync(path).ConfigureAwait(false);

            if (IsPem(content))
            {
                X509Certificate2 certificate = LoadPem(Encoding.UTF8.GetString(content), credentialDescription.CertificatePassword);
                credentialDescription.Certificate = certificate;
                credentialDescription.CachedValue = certificate;
                return;
            }
        }

        await _builtIn.LoadIfNeededAsync(credentialDescription, parameters).ConfigureAwait(false);
    }

    /// <summary>Whether a <see cref="CredentialSource.Path"/> credential's file is PEM. <c>false</c> when the file can't be read.</summary>
    internal static bool IsPemFile(string? path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && File.Exists(path) && IsPem(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether a certificate file's content is PEM text rather than a PFX.</summary>
    internal static bool IsPem(ReadOnlySpan<byte> content) => content.IndexOf("-----BEGIN"u8) >= 0;

    /// <summary>
    /// Read the private key and certificates from PEM text, and return the certificate whose public key matches the key, with the key attached.
    /// </summary>
    internal static X509Certificate2 LoadPem(string pem, string? password)
    {
        List<string> certificates = [];
        string? keyLabel = null;
        string? key = null;
        ReadOnlySpan<char> rest = pem;

        while (PemEncoding.TryFind(rest, out PemFields fields))
        {
            ReadOnlySpan<char> label = rest[fields.Label];

            if (label.SequenceEqual("CERTIFICATE"))
            {
                certificates.Add(rest[fields.Location].ToString());
            }
            else if (key is null && IsKeyLabel(label))
            {
                keyLabel = label.ToString();
                key = rest[fields.Location].ToString();
            }

            rest = rest[fields.Location.End..];
        }

        if (key is null)
        {
            // PemEncoding doesn't read the legacy OpenSSL form, whose headers sit between the label and the base64.
            if (pem.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal))
            {
                throw new CryptographicException(string.IsNullOrEmpty(password) ? MissingPasswordMessage : LegacyEncryptionMessage);
            }

            // PemEncoding passes over a block it can't decode.
            if (s_keyLabels.Any(label => pem.Contains($"-----BEGIN {label}-----", StringComparison.Ordinal)))
            {
                throw new CryptographicException(DamagedKeyMessage);
            }

            throw new CryptographicException(NoPrivateKeyMessage);
        }

        if (certificates.Count == 0)
        {
            throw new CryptographicException(NoCertificateMessage);
        }

        if (keyLabel == "EC PRIVATE KEY" || !certificates.Any(IsRsaCertificate))
        {
            throw new CryptographicException(NotRsaMessage);
        }

        using RSA privateKey = ImportKey(keyLabel!, key, password);

        foreach (string block in certificates)
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(block);

            try
            {
                return certificate.CopyWithPrivateKey(privateKey);
            }
            catch (ArgumentException)
            {
                // Not the leaf. The others are its chain.
            }
        }

        throw new CryptographicException(MismatchMessage);
    }

    private static bool IsRsaCertificate(string block)
    {
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(block);
        return certificate.PublicKey.Oid.Value == RsaOid;
    }

    private static bool IsKeyLabel(ReadOnlySpan<char> label)
    {
        foreach (string keyLabel in s_keyLabels)
        {
            if (label.SequenceEqual(keyLabel))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Import the private key as RSA. When it's another type of key, it's reported as not RSA. A chain certificate's type says nothing about the key.
    /// </summary>
    private static RSA ImportKey(string label, string key, string? password)
    {
        bool encrypted = label == "ENCRYPTED PRIVATE KEY";

        if (encrypted && string.IsNullOrEmpty(password))
        {
            throw new CryptographicException(MissingPasswordMessage);
        }

        RSA rsa = RSA.Create();

        try
        {
            if (encrypted)
            {
                rsa.ImportFromEncryptedPem(key, password);
            }
            else
            {
                rsa.ImportFromPem(key);
            }

            return rsa;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            rsa.Dispose();

            if (IsOtherKeyType(label, key, password))
            {
                throw new CryptographicException(NotRsaMessage, ex);
            }

            throw encrypted
                ? new CryptographicException(UnreadablePfxMessage, ex)
                : new CryptographicException(ex.Message, ex);
        }
    }

    /// <summary>Whether a PKCS#8 key that didn't import as RSA is another type of key, for example EC.</summary>
    private static bool IsOtherKeyType(string label, string key, string? password)
    {
        try
        {
            if (label == "PRIVATE KEY")
            {
                // The algorithm is the OID in the PrivateKeyInfo's AlgorithmIdentifier.
                PemFields fields = PemEncoding.Find(key);
                AsnReader info = new AsnReader(Convert.FromBase64String(key[fields.Base64Data]), AsnEncodingRules.BER).ReadSequence();
                info.ReadInteger();
                return info.ReadSequence().ReadObjectIdentifier() != RsaOid;
            }

            if (label == "ENCRYPTED PRIVATE KEY")
            {
                using ECDsa ecdsa = ECDsa.Create();
                ecdsa.ImportFromEncryptedPem(key, password);
                return true;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or AsnContentException or FormatException)
        {
        }

        return false;
    }
}
