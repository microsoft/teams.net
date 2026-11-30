// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.Metrics;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.Teams.Core.Diagnostics;

namespace Microsoft.Teams.Core.Hosting;

/// <summary>
/// Checks a bot's credentials once, when the host starts. Loads the certificates in the SharePoint options the file helpers use and logs the ones that don't load,
/// then logs which credential the bot's tokens use, and which one file downloads use or that they have none. When downloads would use a certificate
/// that didn't load, its error is the only line about it. Records both kinds for telemetry.
/// <para>It never loads the bot's own options' credentials. Microsoft.Identity.Web loads those when it first needs them, and the check works out which one
/// they'll use from the SharePoint copies, which come from the same settings.</para>
/// <para><see cref="BotTokenProvider"/> runs it on its first SharePoint token request if the host never started. It only logs, and never throws.</para>
/// </summary>
internal sealed class CredentialCheck(
    BotConfig botConfig,
    IOptionsMonitor<MicrosoftIdentityApplicationOptions> applicationOptions,
    IOptionsMonitor<ManagedIdentityOptions>? managedIdentityOptions,
    ICredentialsLoader credentialsLoader,
    ILogger logger) : IHostedService
{
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;
    private IReadOnlyList<KeyValuePair<string, CredentialDescription>>? _configured;

    /// <summary>What to do when there's no credential for file downloads.</summary>
    internal string Fix => FixFor(botConfig.SectionName, botConfig.FromLegacyTeamsSection);

    /// <summary>The section's credential entries as configured, by key, to name an entry by the setting it came from.</summary>
    internal IReadOnlyList<KeyValuePair<string, CredentialDescription>> Configured => _configured ??= ReadConfigured(botConfig.MsalConfigurationSection);

    /// <summary>Whether the check has run, so the SharePoint options' certificates have been loaded.</summary>
    internal bool Completed => _completed.Task.IsCompleted;

    public Task StartAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Run the check the first time this is called. Every call waits for that run to finish.
    /// <para>Cancelling <paramref name="cancellationToken"/> stops only this caller's wait. The check still finishes on its own, because later SharePoint token requests wait for it.</para>
    /// </summary>
    /// <param name="cancellationToken">A token to stop waiting: the host's, when it starts, or a token request's.</param>
    internal Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = RunAndCompleteAsync();
        }

        return _completed.Task.WaitAsync(cancellationToken);
    }

    private async Task RunAndCompleteAsync()
    {
        try
        {
            await RunAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The check only logs. It must not stop the host or fail a token request.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.CredentialCheckFailed(botConfig.SectionName, ex.Message);
        }
        finally
        {
            _completed.TrySetResult();
        }
    }

    /// <summary>Describe the credential the named options use, or <c>null</c> when they have none.</summary>
    internal string? Describe(string optionsName)
    {
        BotTokenProvider.CreateOptions(optionsName, managedIdentityOptions, out ManagedIdentityOptions? managedIdentity);
        return Describe(botConfig.SectionName, applicationOptions.Get(optionsName).ClientCredentials, managedIdentity, Configured);
    }

    /// <summary>
    /// Describe the credential Microsoft.Identity.Web uses from a credential list: the first entry that loads, which is a client secret,
    /// a certificate that loaded, or a signed assertion. When none does, the first certificate, which didn't load. <c>null</c> when there's nothing.
    /// </summary>
    internal static string? Describe(
        string sectionName,
        IEnumerable<CredentialDescription>? credentials,
        ManagedIdentityOptions? managedIdentity,
        IReadOnlyList<KeyValuePair<string, CredentialDescription>> configured)
    {
        if (managedIdentity is not null)
        {
            return $"the managed identity {managedIdentity.UserAssignedClientId}";
        }

        string? notLoaded = null;
        int position = 0;

        foreach (CredentialDescription credential in credentials ?? [])
        {
            string setting = SettingFor(sectionName, credential, position++, configured);

            switch (credential.CredentialType)
            {
                case CredentialType.Certificate when credential is { Skip: false, Certificate: not null }:
                    return $"the certificate from {setting}";
                case CredentialType.Certificate:
                    notLoaded ??= $"the certificate from {setting}";
                    break;
                case CredentialType.Secret when !credential.Skip:
                    return "a client secret";
                case CredentialType.SignedAssertion when !credential.Skip:
                    return DescribeSignedAssertion(credential, setting);
                default:
                    break;
            }
        }

        return notLoaded;
    }

    internal static string FixFor(string sectionName, bool fromLegacyTeamsSection)
    {
        string fix = $"add a certificate, a federated identity credential or a managed identity (SourceType SignedAssertionFromManagedIdentity) to {sectionName}:ClientCredentials, after the client secret";
        return fromLegacyTeamsSection ? $"move the {BotConfig.LegacySectionName} settings to the {sectionName} section, then {fix}" : fix;
    }

    /// <summary>
    /// The section's credential entries as configured, by key. The bound lists have other positions: the SharePoint list leaves the secrets out,
    /// and each registration that binds the section adds another copy of its entries.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, CredentialDescription>> ReadConfigured(IConfiguration? section)
    {
        List<KeyValuePair<string, CredentialDescription>> configured = [];

        foreach (IConfigurationSection child in section?.GetSection("ClientCredentials").GetChildren() ?? [])
        {
            if (child.Get<CredentialDescription>() is { } credential)
            {
                configured.Add(new(child.Key, credential));
            }
        }

        return configured;
    }

    /// <summary>
    /// Name an entry by its key in the section: <c>{Section}:ClientCredentials:{i}</c>. An entry that isn't in the section, such as one added in code, is named by its position.
    /// </summary>
    internal static string SettingFor(string sectionName, CredentialDescription credential, int position, IReadOnlyList<KeyValuePair<string, CredentialDescription>> configured)
    {
        foreach ((string key, CredentialDescription candidate) in configured)
        {
            if (IsSameEntry(credential, candidate))
            {
                return $"{sectionName}:ClientCredentials:{key}";
            }
        }

        return $"{sectionName}:ClientCredentials:{position}";
    }

    /// <summary>The reason a certificate didn't load, in the words the other Teams SDKs use where there's one for it.</summary>
    internal static string ReasonFor(CredentialDescription credential, string setting, Exception exception)
    {
        if (exception.Message == PathCertificateLoader.MissingPasswordMessage)
        {
            return $"the private key is encrypted. Set {setting}:CertificatePassword";
        }

        // Microsoft.Identity.Web reads a file that isn't PEM, and its errors don't say which of these went wrong.
        if (credential.SourceType == CredentialSource.Path && credential.CertificateDiskPath is { Length: > 0 } path)
        {
            if (!File.Exists(path))
            {
                return $"the file {path} doesn't exist";
            }

            if (exception is CryptographicException && !PathCertificateLoader.IsPemFile(path))
            {
                return PathCertificateLoader.UnreadablePfxMessage;
            }
        }

        if (credential.SourceType == CredentialSource.Base64Encoded)
        {
            if (exception is FormatException)
            {
                return $"{setting}:Base64EncodedValue isn't valid base64";
            }

            if (exception is CryptographicException)
            {
                return PathCertificateLoader.UnreadablePfxMessage;
            }
        }

        // The log line adds its own period.
        return exception.Message.TrimEnd().TrimEnd('.');
    }

    private async Task RunAsync()
    {
        string sectionName = botConfig.SectionName;
        string sharePointOptionsName = BotTokenProvider.SharePointOptionsName(sectionName);
        List<CredentialDescription> sharePointCredentials = (applicationOptions.Get(sharePointOptionsName).ClientCredentials ?? []).ToList();
        HashSet<string> loaded = new(StringComparer.Ordinal);
        HashSet<string> skipped = new(StringComparer.Ordinal);
        int position = 0;

        // Only the SharePoint options' copies are loaded. Each set of options has its own copies of the entries.
        foreach (CredentialDescription credential in sharePointCredentials)
        {
            string setting = SettingFor(sectionName, credential, position++, Configured);

            // A repeated copy comes after the first, so the first decides what's used.
            if (credential.CredentialType != CredentialType.Certificate || !loaded.Add(setting))
            {
                // Otherwise Microsoft.Identity.Web would load the repeated copy and use it.
                if (skipped.Contains(setting))
                {
                    credential.Skip = true;
                }

                continue;
            }

            if (await LoadAsync(credential, setting).ConfigureAwait(false) is { } reason)
            {
                if (credential.Skip)
                {
                    skipped.Add(setting);
                }

                logger.CertificateNotLoaded(setting, reason, sectionName);
            }
        }

        (string mainKind, CredentialDescription? mainCertificate, string? credentialUsed) = PredictMainCredential(sharePointCredentials);

        BotTokenProvider.CreateOptions(sharePointOptionsName, managedIdentityOptions, out ManagedIdentityOptions? sharePointManagedIdentity);
        CredentialDescription? sharePointEntry = sharePointManagedIdentity is null ? SharePointEntryOf(applicationOptions.Get(sharePointOptionsName), loaded: true) : null;
        string sharePointKind = sharePointManagedIdentity is null ? KindOf(sharePointEntry) : Telemetry.AuthCredentialKinds.ManagedIdentity;

        Telemetry.RecordConfiguredCredentials(sectionName,
        [
            Point(Telemetry.AuthCredentialUses.Main, mainKind, mainCertificate),
            Point(Telemetry.AuthCredentialUses.SharePoint, sharePointKind, sharePointEntry),
        ]);

        if (credentialUsed is null)
        {
            return;
        }

        logger.UsingCredential(credentialUsed);

        if (Describe(sharePointOptionsName) is not { } sharePointCredential)
        {
            logger.NoSharePointCredential(Fix);
        }
        // A certificate that didn't load was reported above. Naming it here as the credential downloads use would contradict that.
        else if (sharePointEntry is null || (IsUsable(sharePointEntry) && (sharePointEntry.Certificate is null || ReasonFor(sharePointEntry) is null)))
        {
            logger.UsingSharePointCredential(sharePointCredential);
        }
    }

    /// <summary>Load a certificate with the loader token acquisition uses. Returns why it didn't load, or <c>null</c> when it did.</summary>
    private async Task<string?> LoadAsync(CredentialDescription credential, string setting)
    {
        try
        {
            await credentialsLoader.LoadCredentialsIfNeededAsync(credential).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Reported, as Microsoft.Identity.Web skips a certificate that doesn't load.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return ReasonFor(credential, setting, ex);
        }

        string? reason = ReasonFor(credential);

        // Microsoft.Identity.Web would use a certificate with no private key or a key that isn't RSA, and MSAL would then fail. Skipping it makes it use the next credential.
        if (reason is not null && credential.Certificate is not null)
        {
            credential.Skip = true;
        }

        return reason;
    }

    /// <summary>Why a certificate that loaded without an error can't be used, or <c>null</c> when it can.</summary>
    internal static string? ReasonFor(CredentialDescription credential)
    {
        if (credential.Certificate is null)
        {
            return "the certificate wasn't found";
        }

        // Microsoft.Identity.Web loads a certificate with no private key, or with any key type, but MSAL can sign only with an RSA private key.
        if (!credential.Certificate.HasPrivateKey)
        {
            return PathCertificateLoader.NoPrivateKeyMessage;
        }

        return credential.Certificate.PublicKey.Oid.Value == PathCertificateLoader.RsaOid ? null : PathCertificateLoader.NotRsaMessage;
    }

    /// <summary>
    /// The credential the bot's own options use, worked out without loading anything: the first entry Microsoft.Identity.Web can use.
    /// A certificate that hasn't loaded there is judged by its copy in the SharePoint options, which this check has loaded from the same setting.
    /// Returns its kind, the entry when it's a certificate, and a description for the log, which is <c>null</c> when there's no credential.
    /// </summary>
    private (string Kind, CredentialDescription? Certificate, string? Description) PredictMainCredential(IReadOnlyList<CredentialDescription> sharePointCredentials)
    {
        string sectionName = botConfig.SectionName;
        BotTokenProvider.CreateOptions(sectionName, managedIdentityOptions, out ManagedIdentityOptions? managedIdentity);

        if (managedIdentity is not null)
        {
            return (Telemetry.AuthCredentialKinds.ManagedIdentity, null, $"the managed identity {managedIdentity.UserAssignedClientId}");
        }

        (string, CredentialDescription?, string?)? notLoaded = null;
        int position = 0;

        foreach (CredentialDescription credential in applicationOptions.Get(sectionName).ClientCredentials ?? [])
        {
            string setting = SettingFor(sectionName, credential, position++, Configured);

            switch (credential.CredentialType)
            {
                case CredentialType.Secret when !credential.Skip:
                    return (Telemetry.AuthCredentialKinds.ClientSecret, null, "a client secret");
                case CredentialType.SignedAssertion when !credential.Skip:
                    return (Telemetry.AuthCredentialKinds.FederatedIdentity, null, DescribeSignedAssertion(credential, setting));
                case CredentialType.Certificate when !credential.Skip:
                    // Loaded already when the bot got a token before the check ran.
                    CredentialDescription? copy = credential.Certificate is not null ? credential : sharePointCredentials.FirstOrDefault(candidate => IsSameEntry(candidate, credential));

                    if (copy?.Certificate is not null)
                    {
                        return (Telemetry.AuthCredentialKinds.Certificate, credential, $"the certificate from {setting}");
                    }

                    // An entry added in code has no copy, so whether it loads isn't known until it's used.
                    if (copy is null)
                    {
                        return (Telemetry.AuthCredentialKinds.Certificate, credential, $"the certificate from {setting}");
                    }

                    notLoaded ??= (Telemetry.AuthCredentialKinds.Certificate, credential, $"the certificate from {setting}");
                    break;
                case CredentialType.Certificate:
                    notLoaded ??= (Telemetry.AuthCredentialKinds.Certificate, credential, $"the certificate from {setting}");
                    break;
                default:
                    break;
            }
        }

        return notLoaded ?? (Telemetry.AuthCredentialKinds.None, null, null);
    }

    /// <summary>
    /// The entry the SharePoint options use: the first certificate or signed assertion. Once the check has loaded the certificates, one that didn't load
    /// is passed over, as Microsoft.Identity.Web passes over it. When nothing is usable, the first entry, which fails when used. <c>null</c> when there's
    /// no entry or no client id.
    /// </summary>
    internal static CredentialDescription? SharePointEntryOf(MicrosoftIdentityApplicationOptions options, bool loaded)
    {
        if (string.IsNullOrEmpty(options.ClientId))
        {
            return null;
        }

        CredentialDescription? first = null;

        foreach (CredentialDescription credential in options.ClientCredentials ?? [])
        {
            if (credential.CredentialType is not (CredentialType.Certificate or CredentialType.SignedAssertion))
            {
                continue;
            }

            first ??= credential;

            if (!loaded || IsUsable(credential))
            {
                return credential;
            }
        }

        return first;
    }

    /// <summary>Whether Microsoft.Identity.Web can use a certificate or signed assertion entry once the check has loaded the certificates: it isn't skipped, and a certificate has loaded.</summary>
    private static bool IsUsable(CredentialDescription credential) =>
        !credential.Skip && (credential.CredentialType == CredentialType.SignedAssertion || credential.Certificate is not null);

    /// <summary>The <c>auth.credential.kind</c> value for an entry: <c>certificate</c>, <c>federated_identity</c> or <c>client_secret</c>, and <c>none</c> for no entry.</summary>
    internal static string KindOf(CredentialDescription? credential) => credential?.CredentialType switch
    {
        CredentialType.Certificate => Telemetry.AuthCredentialKinds.Certificate,
        CredentialType.SignedAssertion => Telemetry.AuthCredentialKinds.FederatedIdentity,
        CredentialType.Secret => Telemetry.AuthCredentialKinds.ClientSecret,
        _ => Telemetry.AuthCredentialKinds.None,
    };

    /// <summary>
    /// Where a certificate entry is loaded from, for the <c>auth.certificate.source</c> tag: <c>pem</c> or <c>pfx</c> for a file, <c>base64</c>,
    /// <c>store</c>, <c>key_vault</c> or <c>other</c>. <c>null</c> when the file can't be read to tell PEM from PFX.
    /// </summary>
    internal static string? CertificateSourceOf(CredentialDescription credential)
    {
        switch (credential.SourceType)
        {
            case CredentialSource.Path:
                if (string.IsNullOrEmpty(credential.CertificateDiskPath))
                {
                    return null;
                }

                try
                {
                    return PathCertificateLoader.IsPem(File.ReadAllBytes(credential.CertificateDiskPath))
                        ? Telemetry.AuthCertificateSources.Pem
                        : Telemetry.AuthCertificateSources.Pfx;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException or ArgumentException)
                {
                    return null;
                }

            case CredentialSource.Base64Encoded:
                return Telemetry.AuthCertificateSources.Base64;
            case CredentialSource.StoreWithThumbprint or CredentialSource.StoreWithDistinguishedName:
                return Telemetry.AuthCertificateSources.Store;
            case CredentialSource.KeyVault:
                return Telemetry.AuthCertificateSources.KeyVault;
            default:
                return Telemetry.AuthCertificateSources.Other;
        }
    }

    /// <summary>A point for the <c>teams.auth.credentials</c> gauge. Only the use, the kind and a certificate's source, never a secret, a path or a thumbprint.</summary>
    private static Measurement<int> Point(string use, string kind, CredentialDescription? entry)
    {
        List<KeyValuePair<string, object?>> tags =
        [
            new(Telemetry.Tags.AuthCredentialUse, use),
            new(Telemetry.Tags.AuthCredentialKind, kind),
        ];

        if (entry is { CredentialType: CredentialType.Certificate } && CertificateSourceOf(entry) is { } source)
        {
            tags.Add(new(Telemetry.Tags.AuthCertificateSource, source));
        }

        return new Measurement<int>(1, tags);
    }

    private static string DescribeSignedAssertion(CredentialDescription credential, string setting) => credential.SourceType switch
    {
        CredentialSource.SignedAssertionFromManagedIdentity when string.IsNullOrEmpty(credential.ManagedIdentityClientId)
            => "a federated identity credential through the system-assigned managed identity",
        CredentialSource.SignedAssertionFromManagedIdentity
            => $"a federated identity credential through the managed identity {credential.ManagedIdentityClientId}",
        CredentialSource.SignedAssertionFilePath => $"a signed assertion from the file in {setting}",
        CredentialSource.CustomSignedAssertion => "a custom signed assertion",
        _ => $"a signed assertion from {setting}",
    };

    private static bool IsSameEntry(CredentialDescription a, CredentialDescription b) =>
        a.SourceType == b.SourceType
        && a.CertificateDiskPath == b.CertificateDiskPath
        && a.CertificatePassword == b.CertificatePassword
        && a.Base64EncodedValue == b.Base64EncodedValue
        && a.CertificateStorePath == b.CertificateStorePath
        && a.CertificateThumbprint == b.CertificateThumbprint
        && a.CertificateDistinguishedName == b.CertificateDistinguishedName
        && a.KeyVaultUrl == b.KeyVaultUrl
        && a.KeyVaultCertificateName == b.KeyVaultCertificateName
        && a.ClientSecret == b.ClientSecret
        && a.ManagedIdentityClientId == b.ManagedIdentityClientId
        && a.SignedAssertionFileDiskPath == b.SignedAssertionFileDiskPath
        && a.CustomSignedAssertionProviderName == b.CustomSignedAssertionProviderName;
}
