// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Identity.Abstractions;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Hosting;

namespace Microsoft.Teams.Core.UnitTests.Hosting;

public partial class BotTokenProviderSharePointTests
{
    // ── Telemetry: the credentials the bot has configured, and the tokens issued for a client secret that GetAppTokenAsync returns for SharePoint ──

    private static readonly string[] s_credentialTagKeys = ["auth.credential.use", "auth.credential.kind", "auth.certificate.source"];

    private static readonly string[] s_credentialTagValues =
        ["main", "sharepoint", "client_secret", "certificate", "federated_identity", "managed_identity", "none", "pem", "pfx", "base64", "store", "key_vault", "other"];

    [Fact]
    public async Task GetAppTokenAsync_CountsEachTokenIssuedForASecret_ItReturnsForASharePointScope()
    {
        Acquirer acquirer = new(SecretIssuedToken, SecretIssuedToken, SecretIssuedToken, CertificateIssuedToken);
        RecordingLogger logger = new();
        BotTokenProvider provider = Provider(acquirer, logger, SharePointOptions("certificate"), main: SharePointOptions("secret"));
        using Measurements<long> counted = new("teams.auth.app_token.client_secret_sharepoint");

        await provider.GetAppTokenAsync(SharePointScope, FileTenant);
        await provider.GetAppTokenAsync(SharePointScope, FileTenant);
        await provider.GetAppTokenAsync(GraphScope, FileTenant);
        await provider.GetAppTokenAsync(SharePointScope, FileTenant);

        Assert.Equal([1L, 1L], counted.Values.Select(m => m.Value));

        // No tags, so no scope, tenant or token.
        Assert.All(counted.Values, m => Assert.Empty(m.Tags));
        Assert.Equal([L5()], Logged(logger));
    }

    /// <summary>
    /// The download helpers' <c>auth.outbound</c> span says when the cache returned a token issued for a client secret and the token was requested again.
    /// No other span is tagged, so the developer's own spans are left alone.
    /// </summary>
    [Theory]
    [InlineData("auth.outbound", true, true)]
    [InlineData("auth.outbound", false, false)]
    [InlineData("not-a-real-span", true, false)]
    public async Task Download_TagsItsSpan_WhenItDropsACachedTokenIssuedForASecret(string spanName, bool cachedTokenIssuedForASecret, bool tagged)
    {
        Acquirer acquirer = cachedTokenIssuedForASecret ? new(SecretIssuedToken, CertificateIssuedToken) : new(CertificateIssuedToken);
        BotTokenProvider provider = DownloadProvider(acquirer, new RecordingLogger());
        using ActivitySource source = new("Microsoft.Teams.Core.UnitTests.SharePoint");
        using ActivityListener listener = new()
        {
            ShouldListenTo = s => ReferenceEquals(s, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using Activity? span = source.StartActivity(spanName, ActivityKind.Client);

        Assert.Equal(CertificateIssuedToken, await provider.GetSharePointTokenForDownloadAsync(SharePointScope, FileTenant));
        Assert.Equal(tagged ? (object)true : null, span!.GetTagItem("auth.token.cached_secret_dropped"));
    }

    [Theory]
    [InlineData("", "managed_identity")]
    [InlineData("fic", "federated_identity")]
    [InlineData("secret,fic", "federated_identity")]
    [InlineData("system-fic", "federated_identity")]
    [InlineData("assertion-file", "federated_identity")]
    [InlineData("custom", "federated_identity")]
    [InlineData("certificate", "certificate")]
    [InlineData("secret,pem", "certificate")]
    [InlineData("secret,missing-pem", "certificate")]
    [InlineData("missing-pem,fic", "federated_identity")]
    [InlineData("secret", "none")]
    [InlineData("legacy", "none")]
    public async Task GetSharePointCredentialKindAsync_NamesTheKindOfTheSharePointCredential(string configured, string kind)
    {
        using BotSettings settings = BotSettings.With(configured == "legacy" ? "secret" : configured);
        using ServiceProvider services = Services(configured == "legacy" ? LegacyTeamsSection() : settings.Config, s => s.AddBotApplication(), new RecordingLogger());

        Assert.Equal(kind, await services.GetRequiredKeyedService<BotTokenProvider>("AzureAd").GetSharePointCredentialKindAsync());
    }

    /// <summary>
    /// At startup the <c>teams.auth.credentials</c> gauge gets one point for the bot's own credential and one for the SharePoint credential. A point has only
    /// the use, the kind and where a certificate is loaded from, so never a secret, a path or a thumbprint. A certificate file that can't be read has no source.
    /// </summary>
    [Theory]
    [InlineData("", "main/managed_identity", "sharepoint/managed_identity")]
    [InlineData("fic", "main/federated_identity", "sharepoint/federated_identity")]
    [InlineData("secret,fic", "main/client_secret", "sharepoint/federated_identity")]
    [InlineData("secret,pem", "main/client_secret", "sharepoint/certificate/pem")]
    [InlineData("secret,certificate", "main/client_secret", "sharepoint/certificate/base64")]
    [InlineData("pem,secret", "main/certificate/pem", "sharepoint/certificate/pem")]
    [InlineData("secret,missing-pem", "main/client_secret", "sharepoint/certificate")]
    [InlineData("missing-pem,fic", "main/federated_identity", "sharepoint/federated_identity")]
    [InlineData("secret", "main/client_secret", "sharepoint/none")]
    [InlineData("legacy", "main/client_secret", "sharepoint/none")]
    public async Task AtStartup_RecordsTheKindsOfCredentialConfigured_AndNothingElse(string configured, string main, string sharePoint)
    {
        Telemetry.ClearConfiguredCredentials();

        try
        {
            using BotSettings settings = BotSettings.With(configured == "legacy" ? "secret" : configured);
            using ServiceProvider services = Services(configured == "legacy" ? LegacyTeamsSection() : settings.Config, s => s.AddBotApplication(), new RecordingLogger());
            using Measurements<int> points = new("teams.auth.credentials");

            await StartAsync(services);
            points.RecordObservableInstruments();

            Assert.Equal([main, sharePoint], points.Values.Select(p => PointOf(p.Tags)));
            Assert.All(points.Values, p => Assert.Equal(1, p.Value));
            Assert.All(points.Values.SelectMany(p => p.Tags), tag =>
            {
                Assert.Contains(tag.Key, s_credentialTagKeys);
                Assert.Contains(Assert.IsType<string>(tag.Value), s_credentialTagValues);
            });
        }
        finally
        {
            Telemetry.ClearConfiguredCredentials();
        }
    }

    [Theory]
    [InlineData("pem", "pem")]
    [InlineData("pfx", "pfx")]
    [InlineData("missing", null)]
    [InlineData("base64", "base64")]
    [InlineData("store-thumbprint", "store")]
    [InlineData("store-name", "store")]
    [InlineData("key-vault", "key_vault")]
    [InlineData("no-file", null)]
    [InlineData("certificate-object", "other")]
    public void CertificateSourceOf_SaysWhereTheCertificateIsLoadedFrom(string configured, string? source)
    {
        using TestFolder folder = new();
        using TestCertificate certificate = TestCertificate.CreateRsa();
        CredentialDescription credential = configured switch
        {
            "pem" => new() { SourceType = CredentialSource.Path, CertificateDiskPath = folder.Write("bot.pem", certificate.Pem) },
            "pfx" => new() { SourceType = CredentialSource.Path, CertificateDiskPath = folder.Write("bot.pfx", certificate.Pfx(null)) },
            "missing" => new() { SourceType = CredentialSource.Path, CertificateDiskPath = folder.PathFor("bot.pem") },
            "base64" => new() { SourceType = CredentialSource.Base64Encoded, Base64EncodedValue = Convert.ToBase64String(certificate.Pfx(null)) },
            "store-thumbprint" => new() { SourceType = CredentialSource.StoreWithThumbprint },
            "store-name" => new() { SourceType = CredentialSource.StoreWithDistinguishedName },
            "key-vault" => new() { SourceType = CredentialSource.KeyVault },
            "no-file" => new() { SourceType = CredentialSource.Path },
            "certificate-object" => new() { SourceType = CredentialSource.Certificate, Certificate = certificate.Certificate },
            _ => throw new ArgumentOutOfRangeException(nameof(configured), configured, null),
        };

        Assert.Equal(source, CredentialCheck.CertificateSourceOf(credential));
    }

    private static string PointOf(KeyValuePair<string, object?>[] tags) => string.Join('/', tags.Select(t => t.Value));

    /// <summary>Records each measurement of one of the Core meter's instruments, with its tags.</summary>
    private sealed class Measurements<T> : IDisposable where T : struct
    {
        private readonly MeterListener _listener = new();
        private readonly List<(T Value, KeyValuePair<string, object?>[] Tags)> _values = [];

        public Measurements(string instrumentName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CoreTelemetryNames.MeterName && instrument.Name == instrumentName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<T>((_, value, tags, _) =>
            {
                lock (_values)
                {
                    _values.Add((value, tags.ToArray()));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(T Value, KeyValuePair<string, object?>[] Tags)> Values
        {
            get
            {
                lock (_values)
                {
                    return [.. _values];
                }
            }
        }

        public void RecordObservableInstruments() => _listener.RecordObservableInstruments();

        public void Dispose() => _listener.Dispose();
    }
}
