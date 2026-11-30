// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Web;
using Microsoft.Teams.Apps.Files;

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// Reading a download URL's expiry, which tells an expired URL from a refused request after a <c>401</c> or <c>403</c>.
/// <para><see cref="UrlExpiry"/> is internal, so the theories take its name.</para>
/// </summary>
public class DownloadUrlExpiryTests
{
    private const string DownloadUrl = "https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx?UniqueId=1";
    private const string GrantParameter = "tempauth";

    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The <c>exp</c> claim, in seconds, for a time <paramref name="minutes"/> from <see cref="Now"/>.</summary>
    private static long ExpIn(int minutes) => Now.AddMinutes(minutes).ToUnixTimeSeconds();

    private static string Claims(long exp) => $"{{\"exp\":{exp.ToString(CultureInfo.InvariantCulture)}}}";

    private static string Segment(string json, bool urlSafe = true)
    {
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        return urlSafe ? base64.TrimEnd('=').Replace('+', '-').Replace('/', '_') : base64;
    }

    /// <summary>A stand-in grant: the claims between filler segments, or after <paramref name="firstJson"/> when it's given.</summary>
    private static string GrantOf(string claimsJson, string? firstJson = null) => $"{(firstJson is null ? "x" : Segment(firstJson))}.{Segment(claimsJson)}.x";

    private static Uri UrlWith(string grant, string name = GrantParameter) => new($"{DownloadUrl}&{name}={Uri.EscapeDataString(grant)}");

    [Theory]
    [InlineData(-60, "Expired")]
    [InlineData(1, "Fresh")]
    [InlineData(60, "Fresh")]
    public void ReadsAnExp_StillInTheFuture_AsFresh_AndAnyOtherAsExpired(int minutesFromNow, string expected)
        => Assert.Equal(expected, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(Claims(ExpIn(minutesFromNow)))), Now).ToString());

    /// <summary>An <c>exp</c> of exactly now has passed. One a second later hasn't.</summary>
    [Theory]
    [InlineData(-1, "Expired")]
    [InlineData(0, "Expired")]
    [InlineData(1, "Fresh")]
    public void ReadsAnExp_AtTheSecond(int secondsFromNow, string expected)
        => Assert.Equal(expected, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(Claims(Now.AddSeconds(secondsFromNow).ToUnixTimeSeconds()))), Now).ToString());

    [Fact]
    public void UsesTheCurrentTime_WhenNoneIsGiven()
    {
        long exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

        Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(Claims(exp)))));
    }

    [Theory]
    [InlineData("tempauth")]
    [InlineData("TempAuth")]
    [InlineData("TEMPAUTH")]
    [InlineData("temp%61uth")]
    public void ReadsTheGrant_FromItsParameter_InAnyCase(string name)
        => Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(Claims(ExpIn(60))), name), Now));

    [Fact]
    public void ReadsTheSyntheticPreAuthorizedGrantTheTestsShare_AsExpired()
        => Assert.Equal(UrlExpiry.Expired, DownloadUrlExpiry.ExpiryOf(UrlWith(PreAuthorizedGrants.Expired), Now));

    [Fact]
    public void ReadsAnExp_HeldAsADigitOnlyString()
    {
        string claims = $"{{\"exp\":\"{ExpIn(60).ToString(CultureInfo.InvariantCulture)}\"}}";

        Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(claims)), Now));
    }

    [Fact]
    public void ReadsAnExp_HeldAsAFractionalNumber()
    {
        string claims = $"{{\"aud\":\"x\",\"exp\":{ExpIn(60).ToString(CultureInfo.InvariantCulture)}.5}}";

        Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(claims)), Now));
    }

    [Fact]
    public void ReadsANegativeExp_AsExpired()
        => Assert.Equal(UrlExpiry.Expired, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf("{\"aud\":\"x\",\"exp\":-1}")), Now));

    [Fact]
    public void ReadsAGrant_WithExtraSegments()
        => Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith($"{GrantOf(Claims(ExpIn(60)))}.more"), Now));

    [Fact]
    public void SkipsAnArraySegment_AndUsesTheClaimsAfterIt()
        => Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(Claims(ExpIn(60)), "[\"exp\",\"aud\"]")), Now));

    [Fact]
    public void ReadsAPaddedStandardAlphabetSegment_WhosePlusArrivedAsASpace()
    {
        string segment = Segment($"{{\"aud\":\"x\",\"exp\":{ExpIn(60).ToString(CultureInfo.InvariantCulture)},\"pad\":\"~~~???\"}}", urlSafe: false);
        // Left unencoded, as in a URL whose grant wasn't URL-encoded, so query parsing turns the `+` into a space.
        Uri url = new($"{DownloadUrl}&{GrantParameter}=x.{segment}.x");

        Assert.Matches(@"\+.*/.*=$", segment);
        Assert.Contains(' ', HttpUtility.ParseQueryString(url.Query)[GrantParameter]!);
        Assert.Equal(UrlExpiry.Fresh, DownloadUrlExpiry.ExpiryOf(url, Now));
    }

    [Theory]
    [InlineData("\"tomorrow\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"1794402000.5\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("1e400")]
    [InlineData("{\"seconds\":1794402000}")]
    public void ReadsAnExp_ThatIsntAFiniteNumberOrADigitOnlyString_AsUnknown(string expJson)
        => Assert.Equal(UrlExpiry.Unknown, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf($"{{\"aud\":\"x\",\"exp\":{expJson}}}")), Now));

    [Fact]
    public void ReadsADigitOnlyExp_TooLongForADouble_AsUnknown()
        => Assert.Equal(UrlExpiry.Unknown, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf($"{{\"aud\":\"x\",\"exp\":\"{new string('9', 400)}\"}}")), Now));

    [Theory]
    [InlineData("https://contoso.sharepoint.com/personal/a/_layouts/15/download.aspx")]
    [InlineData(DownloadUrl)]
    [InlineData(DownloadUrl + "&tempauth=not-a-real-tempauth")]
    [InlineData(DownloadUrl + "&tempauth=")]
    [InlineData(DownloadUrl + "&tempauth")]
    [InlineData(DownloadUrl + "&tempauth=not.a.real.grant")]
    [InlineData(DownloadUrl + "&tempauthx=x.eyJleHAiOjF9.x")]
    [InlineData(DownloadUrl + "&grant=x.eyJleHAiOjF9.x")]
    public void ReadsAUrl_WithNoGrantThatCanBeRead_AsUnknown(string url)
        => Assert.Equal(UrlExpiry.Unknown, DownloadUrlExpiry.ExpiryOf(new Uri(url), Now));

    [Theory]
    [InlineData("{\"iss\":\"x\"}")]
    [InlineData("{\"aud\":\"x\"}")]
    public void ReadsClaims_WithNoExp_AsUnknown(string claimsJson)
        => Assert.Equal(UrlExpiry.Unknown, DownloadUrlExpiry.ExpiryOf(UrlWith(GrantOf(claimsJson)), Now));

    /// <summary>A segment with an <c>aud</c> but no <c>exp</c> is skipped, so a later segment's <c>exp</c> is read.</summary>
    [Theory]
    [InlineData(60, "Fresh")]
    [InlineData(-60, "Expired")]
    public void ReadsTheExp_InALaterSegment_ThanOneWithOnlyAnAud(int minutesFromNow, string expected)
    {
        string grant = $"{Segment("{\"aud\":\"x\"}")}.{Segment(Claims(ExpIn(minutesFromNow)))}.x";

        Assert.Equal(Enum.Parse<UrlExpiry>(expected), DownloadUrlExpiry.ExpiryOf(UrlWith(grant), Now));
    }

    /// <summary>A string claim that isn't valid text can't be read as a string, so it's no expiry. <see cref="GrantOf"/> can't build these, as it encodes valid text.</summary>
    [Theory]
    [InlineData("eyJleHAiOiL_In0")] // {"exp":"<0xFF>"}, which isn't valid UTF-8
    [InlineData("eyJleHAiOiJcdUQ4MDAifQ")] // {"exp":"\uD800"}, a lone surrogate
    public void ReadsAStringExp_ThatIsntValidText_AsUnknown(string claimsSegment)
        => Assert.Equal(UrlExpiry.Unknown, DownloadUrlExpiry.ExpiryOf(UrlWith($"x.{claimsSegment}.x"), Now));
}
